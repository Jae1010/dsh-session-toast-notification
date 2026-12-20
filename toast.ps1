#Requires -Version 5.1
<#
.SYNOPSIS
  Shows one Windows toast notification from a base64-encoded JSON payload.

.DESCRIPTION
  Called by the session-toast DSH plugin with Windows PowerShell 5.1, because
  the WinRT notification types it needs are unavailable in PowerShell 7.

  Payload fields: appId, tag, group, sound, volume, lines[], actions[], activationType, launch,
  flash, windowPid; remove=true deletes tag/group from notification history instead of showing.
  Exit codes: 0 shown or removed, 1 failed (the reason goes to stderr).
#>
param(
  [Parameter(Mandatory = $true)][string] $Payload
)

$ErrorActionPreference = 'Stop'

# Windows can silence its own toast sounds in Do Not Disturb or while a
# full-screen app is active, and notification events cannot carry a volume.
# Play the matching Media file through MCI for every volume instead.
$SYSTEM_SOUND_FILES = @{
  'ms-winsoundevent:Notification.Default'  = 'Windows Notify System Generic.wav'
  'ms-winsoundevent:Notification.Reminder' = 'Windows Notify Calendar.wav'
  'ms-winsoundevent:Notification.Mail'     = 'Windows Notify Email.wav'
}

# Windows 10 does not dispatch an unpackaged app's protocol toast activation
# reliably, so clicks arrive through this AUMID's CustomActivator COM server.
# The DSH shell owns com.deepseek.dsh and its activator drops ours; use our own.
$LEGACY_TOAST_APP_ID = 'com.deepseek.dsh'
$OWN_TOAST_APP_ID = 'com.deepseek.dsh.session-toast'
$TOAST_ACTIVATOR_CLSID = '{88A7E2D8-54F6-4BF5-89A0-B19CD6D51157}'
$TOAST_DISPLAY_NAME = 'DeepSeek Harness'

function Resolve-ToastAppId([string] $Requested) {
  if ([string]::IsNullOrWhiteSpace($Requested) -or $Requested -eq $LEGACY_TOAST_APP_ID) { return $OWN_TOAST_APP_ID }
  return $Requested
}

function Set-RegistryString($Key, [string] $Name, [string] $Value) {
  $existing = $Key.GetValue($Name)
  if ($existing -isnot [string] -or $existing -cne $Value) {
    $Key.SetValue($Name, $Value, [Microsoft.Win32.RegistryValueKind]::String)
  }
}

# Register (and refresh) our own AUMID identity, logo, and COM local server.
# Current-user only; every part is best effort so registration trouble cannot
# stop the notification itself.
function Register-ToastActivator([string] $AppId) {
  $activator = Join-Path $PSScriptRoot 'toast-activator.ps1'
  if (-not (Test-Path -LiteralPath $activator)) { return }
  $appKey = $null
  $serverKey = $null
  try {
    $hkcu = [Microsoft.Win32.Registry]::CurrentUser
    $appKey = $hkcu.CreateSubKey('Software\Classes\AppUserModelId\' + $AppId)
    if (-not $appKey) { return }
    Set-RegistryString $appKey 'DisplayName' $TOAST_DISPLAY_NAME
    Set-RegistryString $appKey 'CustomActivator' $TOAST_ACTIVATOR_CLSID
    $icon = Join-Path $PSScriptRoot 'toast-icon.png'
    if (Test-Path -LiteralPath $icon) { Set-RegistryString $appKey 'IconUri' $icon }

    $ps = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    if (-not (Test-Path -LiteralPath $ps)) { $ps = Join-Path $PSHOME 'powershell.exe' }
    $conhost = Join-Path $env:SystemRoot 'System32\conhost.exe'
    $tempDir = [IO.Path]::GetTempPath()
    if (-not [string]::IsNullOrWhiteSpace($env:DSH_SESSION_TOAST_TMP)) { $tempDir = $env:DSH_SESSION_TOAST_TMP }
    $pending = Join-Path $tempDir 'dsh-session-toast-pending.txt'
    $tail = '-File "' + $activator + '" -PendingFile "' + $pending + '"'
    if (Test-Path -LiteralPath $conhost) {
      $server = '"' + $conhost + '" --headless "' + $ps + '" -NoProfile -NonInteractive -ExecutionPolicy Bypass ' + $tail
    } else {
      $server = '"' + $ps + '" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass ' + $tail
    }
    $serverKey = $hkcu.CreateSubKey('Software\Classes\CLSID\' + $TOAST_ACTIVATOR_CLSID + '\LocalServer32')
    if ($serverKey) { Set-RegistryString $serverKey '' $server }
  }
  catch {
    [Console]::Error.WriteLine('toast activator registration failed: ' + $_.Exception.Message)
  }
  finally {
    if ($serverKey) { $serverKey.Dispose() }
    if ($appKey) { $appKey.Dispose() }
  }
}

# Taskbar flashing is the only way a background app can ask for attention in
# the taskbar; it keeps blinking until the window is brought forward.
Add-Type -Namespace DshWin -Name Flash -MemberDefinition @'
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
public struct FLASHWINFO { public uint cbSize; public System.IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool FlashWindowEx(ref FLASHWINFO pwfi);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern System.IntPtr GetForegroundWindow();
'@

Add-Type -Namespace DshSnd -Name Mci -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("winmm.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
public static extern int mciSendStringW(string command, System.Text.StringBuilder ret, int retLen, System.IntPtr hwnd);
'@

# Windows reads the session's message duration when it builds a banner. The XML
# `duration="long"` span is fixed at 25 s and ignores this setting, so plain
# notices leave the attribute out and lend the setting for about one second.
Add-Type -Namespace DshWin -Name Spi -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
public static extern bool GetMessageDuration(uint action, uint param, ref uint value, uint flags);
[System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
public static extern bool SetMessageDuration(uint action, uint param, System.IntPtr value, uint flags);
'@

$SPI_GETMESSAGEDURATION = 0x2016
$SPI_SETMESSAGEDURATION = 0x2017
$TOAST_MIN_SECONDS = 5
$TOAST_BUILD_MS = 1000

function Get-MessageDuration {
  $value = [uint32]0
  if ([DshWin.Spi]::GetMessageDuration([uint32]$SPI_GETMESSAGEDURATION, [uint32]0, [ref]$value, [uint32]0)) {
    return [int]$value
  }
  return -1
}

function Set-MessageDuration([int] $Seconds) {
  return [DshWin.Spi]::SetMessageDuration([uint32]$SPI_SETMESSAGEDURATION, [uint32]0, [IntPtr]$Seconds, [uint32]0)
}

# Concurrent toasts from the plugin must not overwrite each other's borrowed
# system duration; every writer goes through this named mutex and restores only
# the value it planted.
function Start-DurationWindow([int] $Seconds) {
  $requested = [Math]::Max($TOAST_MIN_SECONDS, $Seconds)
  $mutex = New-Object System.Threading.Mutex($false, 'Local\DSH_SessionToast_MessageDuration')
  $held = $false
  try { $held = $mutex.WaitOne(5000) }
  catch [System.Threading.AbandonedMutexException] { $held = $true }
  if (-not $held) {
    try { $mutex.Dispose() } catch { }
    return $null
  }
  $old = Get-MessageDuration
  if (($old -lt 0) -or (-not (Set-MessageDuration $requested))) {
    try { $mutex.ReleaseMutex() } catch { }
    try { $mutex.Dispose() } catch { }
    return $null
  }
  return New-Object PSObject -Property @{ Mutex = $mutex; Held = $true; Old = $old; Applied = $requested }
}

function Stop-DurationWindow($Window) {
  if ($null -eq $Window) { return }
  try {
    if ((Get-MessageDuration) -eq [int]$Window.Applied) {
      [void][DshWin.Spi]::SetMessageDuration([uint32]$SPI_SETMESSAGEDURATION, [uint32]0, [IntPtr]([int]$Window.Old), [uint32]0)
    }
  }
  catch { }
  finally {
    if ($Window.Mutex) {
      if ($Window.Held) { try { $Window.Mutex.ReleaseMutex() } catch { } }
      try { $Window.Mutex.Dispose() } catch { }
    }
    $Window.Mutex = $null
    $Window.Held = $false
  }
}

# MCI plays both wav and mp3. Playback starts without `wait` so the caller can
# restore the borrowed system duration after one second while sound continues;
# Stop-SoundFile closes the device once the clip's remaining time has passed.
function Start-SoundFile([string] $File, [int] $Volume = 100) {
  $alias = 'dshsnd' + [guid]::NewGuid().ToString('N').Substring(0, 6)
  $opened = $false
  foreach ($type in @('mpegvideo', 'waveaudio', '')) {
    if ($type) {
      $command = 'open "' + $File + '" type ' + $type + ' alias ' + $alias
    } else {
      $command = 'open "' + $File + '" alias ' + $alias
    }
    if ([DshSnd.Mci]::mciSendStringW($command, $null, 0, [IntPtr]::Zero) -eq 0) {
      $opened = $true
      break
    }
  }
  if (-not $opened) { return $null }

  # MCI volume is 0..1000, Windows shows it as a percentage.
  if ($Volume -lt 100) {
    $level = [Math]::Max(0, [Math]::Min(100, $Volume)) * 10
    [DshSnd.Mci]::mciSendStringW(('setaudio ' + $alias + ' volume to ' + $level), $null, 0, [IntPtr]::Zero) | Out-Null
  }

  $duration = 6000
  try {
    [DshSnd.Mci]::mciSendStringW(('set ' + $alias + ' time format milliseconds'), $null, 0, [IntPtr]::Zero) | Out-Null
    $buffer = New-Object System.Text.StringBuilder 32
    [DshSnd.Mci]::mciSendStringW(('status ' + $alias + ' length'), $buffer, 32, [IntPtr]::Zero) | Out-Null
    $length = 0
    if ([int]::TryParse($buffer.ToString().Trim(), [ref] $length) -and $length -gt 0) {
      $duration = [Math]::Min($length, 6000)
    }
  }
  catch {
    $duration = 6000
  }

  $clock = [System.Diagnostics.Stopwatch]::StartNew()
  $sent = [DshSnd.Mci]::mciSendStringW(('play ' + $alias + ' from 0 to ' + $duration), $null, 0, [IntPtr]::Zero)
  if ($sent -ne 0) {
    [DshSnd.Mci]::mciSendStringW(('close ' + $alias), $null, 0, [IntPtr]::Zero) | Out-Null
    return $null
  }
  return New-Object PSObject -Property @{ Alias = $alias; Duration = $duration; Clock = $clock }
}

function Stop-SoundFile($Sound) {
  if ($null -eq $Sound) { return }
  $alias = [string]$Sound.Alias
  if ($alias) { [DshSnd.Mci]::mciSendStringW(('close ' + $alias), $null, 0, [IntPtr]::Zero) | Out-Null }
  $Sound.Alias = ''
}

# Flash the window that belongs to the given process. FLASHW_ALL keeps the
# taskbar button blinking (and the caption flashing) until the window is
# activated, which is what a background app is allowed to do. Skipped when the
# window is already in front, so a notification never flashes in your face.
function Invoke-Flash([int] $OwnerPid) {
  try {
    $handle = [IntPtr]::Zero
    $owner = Get-Process -Id $OwnerPid -ErrorAction SilentlyContinue
    if ($owner -and $owner.MainWindowHandle -ne 0) {
      $handle = $owner.MainWindowHandle
    } else {
      $fallback = @(Get-Process -Name 'DeepSeek Harness' -ErrorAction SilentlyContinue |
        Where-Object { $_.MainWindowHandle -ne 0 } |
        Select-Object -First 1)
      if ($fallback.Count -gt 0) { $handle = $fallback[0].MainWindowHandle }
    }
    if ($handle -eq [IntPtr]::Zero) { Write-Output 'flash skipped: no window'; return }

    if ([DshWin.Flash]::GetForegroundWindow() -eq $handle) {
      Write-Output 'flash skipped: already in front'
      return
    }

    $info = New-Object DshWin.Flash+FLASHWINFO
    $info.cbSize = [System.Runtime.InteropServices.Marshal]::SizeOf([type][DshWin.Flash+FLASHWINFO])
    $info.hwnd = $handle
    # FLASHW_ALL (3) | FLASHW_TIMERNOFG (12)
    $info.dwFlags = 15
    $info.uCount = 0
    $info.dwTimeout = 0
    [DshWin.Flash]::FlashWindowEx([ref] $info) | Out-Null
    Write-Output 'flash ok'
  }
  catch {
    Write-Output ('flash failed: ' + $_.Exception.Message)
  }
}

try {
  $json = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String($Payload))
  $data = $json | ConvertFrom-Json

  [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] | Out-Null
  [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime] | Out-Null

  if ($data.remove -eq $true) {
    $removeTag = [string]$data.tag
    if ([string]::IsNullOrWhiteSpace($removeTag)) { throw 'remove payload contains no tag' }
    $removeGroup = [string]$data.group
    if ([string]::IsNullOrWhiteSpace($removeGroup)) { $removeGroup = 'dsh-session-toast' }
    $removeAppId = Resolve-ToastAppId ([string]$data.appId)
    [Windows.UI.Notifications.ToastNotificationManager]::History.Remove($removeTag, $removeGroup, $removeAppId)
    Write-Output 'removed'
    exit 0
  }

  $xml = New-Object Windows.Data.Xml.Dom.XmlDocument
  $toast = $xml.CreateElement('toast')
  # `@($data.actions)` on an absent field yields one $null element, so count
  # only real entries.
  $actions = @($data.actions) | Where-Object { $_ -ne $null }
  # A plain notice asks for its own banner stay: omit the XML duration so
  # Windows reads the session message duration we lend around Show(). A notice
  # with buttons keeps the fixed long span so it is not pulled before clicked.
  $stay = 0
  if ($actions.Count -eq 0) {
    try { $stay = [int]$data.showSeconds } catch { $stay = 0 }
  }
  $useSystemDuration = $stay -gt 0
  if (-not $useSystemDuration) {
    $duration = [string]$data.duration
    if ($duration -eq 'long') { $toast.SetAttribute('duration', 'long') }
    else { $toast.SetAttribute('duration', 'short') }
  }

  # Clicking the body reaches our CustomActivator with `launch` as the invoked
  # arguments. The old protocol mode is remapped for toasts queued by a host
  # from before the activator existed; that is the only mode it supported.
  $activationType = [string]$data.activationType
  if ($activationType -eq 'protocol') { $activationType = 'background' }
  $launch = [string]$data.launch
  if (-not [string]::IsNullOrWhiteSpace($activationType)) { $toast.SetAttribute('activationType', $activationType) }
  if (-not [string]::IsNullOrWhiteSpace($launch)) { $toast.SetAttribute('launch', $launch) }

  $xml.AppendChild($toast) | Out-Null

  $visual = $xml.CreateElement('visual')
  $toast.AppendChild($visual) | Out-Null

  $binding = $xml.CreateElement('binding')
  $binding.SetAttribute('template', 'ToastGeneric')
  $visual.AppendChild($binding) | Out-Null

  foreach ($line in @($data.lines)) {
    $text = [string]$line
    if ([string]::IsNullOrWhiteSpace($text)) { continue }
    $node = $xml.CreateElement('text')
    $node.InnerText = $text
    $binding.AppendChild($node) | Out-Null
  }

  if ($binding.ChildNodes.Count -eq 0) {
    throw 'notification payload contains no text line'
  }

  $volume = 100
  try {
    if ($null -ne $data.volume) { $volume = [Math]::Max(0, [Math]::Min(100, [int]$data.volume)) }
  }
  catch {
    $volume = 100
  }

  # Actions come after <audio>; the schema drops an out-of-order element.
  $audio = $xml.CreateElement('audio')
  $sound = [string]$data.sound
  # `file:<path>` means "play this file instead": mapped system events use
  # their Windows Media clip (see above), and the toast stays silent. Both
  # play after the toast is shown through MCI, which handles wav and mp3.
  $soundFile = ''
  if ($sound -like 'file:*') {
    $soundFile = $sound.Substring(5)
  }
  elseif (-not [string]::IsNullOrWhiteSpace($sound) -and $sound -ne 'silent') {
    $mapped = $SYSTEM_SOUND_FILES[$sound]
    if ($mapped) {
      $candidate = Join-Path (Join-Path $env:WINDIR 'Media') $mapped
      if (Test-Path -LiteralPath $candidate) { $soundFile = $candidate }
    }
  }

  if ($soundFile) {
    $audio.SetAttribute('silent', 'true')
  } elseif ([string]::IsNullOrWhiteSpace($sound)) {
    $audio.SetAttribute('src', 'ms-winsoundevent:Notification.Default')
  } elseif ($sound -eq 'silent') {
    $audio.SetAttribute('silent', 'true')
  } else {
    $audio.SetAttribute('src', $sound)
  }
  $toast.AppendChild($audio) | Out-Null
  if ($actions.Count -gt 0) {
    $actionsNode = $xml.CreateElement('actions')
    $toast.AppendChild($actionsNode) | Out-Null
    foreach ($entry in $actions) {
      $label = [string]$entry.label
      $arguments = [string]$entry.arguments
      if ([string]::IsNullOrWhiteSpace($label) -or [string]::IsNullOrWhiteSpace($arguments)) { continue }
      $action = $xml.CreateElement('action')
      $action.SetAttribute('content', $label)
      $action.SetAttribute('arguments', $arguments)
      # The action arguments reach our COM activator exactly like a body click.
      $action.SetAttribute('activationType', 'background')
      $actionsNode.AppendChild($action) | Out-Null
    }
  }

  $notification = New-Object Windows.UI.Notifications.ToastNotification $xml
  $tag = [string]$data.tag
  if (-not [string]::IsNullOrWhiteSpace($tag)) { $notification.Tag = $tag }
  $group = [string]$data.group
  if (-not [string]::IsNullOrWhiteSpace($group)) { $notification.Group = $group }

  $appId = [string]$data.appId
  $appId = Resolve-ToastAppId $appId
  # Harnesses redirect the hand-off file to scratch space; registering that
  # temporary path would replace the user's real click target.
  if ([string]::IsNullOrWhiteSpace($env:DSH_SESSION_TOAST_TMP)) { Register-ToastActivator $appId }

  $notifier = [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($appId)
  $durationWindow = $null
  $soundHandle = $null
  try {
    if ($useSystemDuration) { $durationWindow = Start-DurationWindow $stay }
    $notifier.Show($notification)
    $bannerClock = [System.Diagnostics.Stopwatch]::StartNew()

    # Blink the taskbar button next to the notification; the sound follows so
    # the blink starts without waiting for a long audio clip to finish.
    $ownerPid = 0
    if ($data.flash -eq $true -and [int]::TryParse([string]$data.windowPid, [ref] $ownerPid) -and $ownerPid -gt 0) {
      Invoke-Flash $ownerPid
    }

    if ($soundFile -and (Test-Path -LiteralPath $soundFile)) {
      $soundHandle = Start-SoundFile $soundFile $volume
    }

    # Windows reads the message duration when it paints the banner, so keep
    # the borrowed value in place for a moment after Show() before restoring.
    # The notice itself stays in notification center until Windows expires it.
    if ($durationWindow) {
      $left = $TOAST_BUILD_MS - [int]$bannerClock.ElapsedMilliseconds
      if ($left -gt 0) { Start-Sleep -Milliseconds $left }
      Stop-DurationWindow $durationWindow
      $durationWindow = $null
    }

    if ($soundHandle) {
      $left = [int]$soundHandle.Duration - [int]$soundHandle.Clock.ElapsedMilliseconds
      if ($left -gt 0) { Start-Sleep -Milliseconds $left }
      Stop-SoundFile $soundHandle
      $soundHandle = $null
    }
  }
  finally {
    Stop-DurationWindow $durationWindow
    if ($soundHandle) { Stop-SoundFile $soundHandle }
  }
  Write-Output 'ok'
  exit 0
}
catch {
  $message = $_.Exception.GetType().FullName + ': ' + $_.Exception.Message
  [Console]::Error.WriteLine($message)
  exit 1
}
