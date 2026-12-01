' Handler for a click on the toast. Windows runs the registered URL handler from
' Explorer, and starting a console program from there pops a black window, so
' the handler is this script under wscript (a GUI process, ~30 ms to start).
'
' The click is handed to the page through one small file. Writing it here keeps
' the path fast: starting PowerShell just to write a file costs about a second,
' which is most of the delay a click used to feel. The file holds the raw URL and
' the plugin parses it, so percent-decoding lives in exactly one place.
Option Explicit

Dim shell, fso, url, target, stream

If WScript.Arguments.Count = 0 Then WScript.Quit 1

url = WScript.Arguments(0)
' Windows may hand the URL over still wrapped in the quotes from the registry.
If Left(url, 1) = """" Then url = Mid(url, 2)
If Right(url, 1) = """" Then url = Left(url, Len(url) - 1)
If Len(url) = 0 Then WScript.Quit 1

Set fso = CreateObject("Scripting.FileSystemObject")

On Error Resume Next
target = fso.BuildPath(fso.GetSpecialFolder(2), "dsh-session-toast-pending.txt")
Set stream = fso.CreateTextFile(target, True, False)
If Err.Number = 0 Then
  stream.Write url
  stream.Close
End If
Err.Clear
On Error GoTo 0

' Answering an approval from the toast should not yank the user's focus away
' from whatever they were doing.
If InStr(1, url, "action=", vbTextCompare) = 0 Then
  Set shell = CreateObject("WScript.Shell")
  ' 1 = normal window, False = do not wait for it. `dsh://open` only brings the
  ' running app forward; the page switches the conversation itself.
  shell.Run "dsh://open", 1, False
End If
