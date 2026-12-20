# 兼容性

这个插件靠 DeepSeek Harness 的公开插件接口工作，没有打进宿主内部。接口一改就可能失效，所以这里记清楚「靠哪些接口」「支持哪些 DSH 版本」。

## DSH 版本

| DSH 版本 | 状态 | 说明 |
| --- | --- | --- |
| 0.3.0-rc.2 | ✅ 支持 | 当前最低支持版本；静态检查与五个行为测试（harness）在当前环境全绿。 |
| 0.3.0-rc.2 之前 | ❌ 不兼容 | 不再支持；安装时会按 `engines.dsh` 拒绝。 |

`package.json` 里声明了 `engines.dsh = ">=0.3.0-rc.2"` 与 `dsh.compatibility.dshReleases`，安装时会按这个校验；更早的 DSH 版本会被拒绝。

## 用到的宿主接口

| 用途 | 接口 | 位置 |
| --- | --- | --- |
| 一轮结束 | `agent/status`（`running` → `idle`） | 宿主侧事件 |
| 第几轮、结束原因、摘要 | `session/event`：`turn/start`、`turn/end`、`assistant/message` | 宿主侧事件 |
| 提问 | `session/event` 的 `tool/call`（`name === 'ask_user_question'`） | 宿主侧事件 |
| 授权 | `session/event` 的 `approval/asked` | 宿主侧事件 |
| goal 抑制 | `session/event` 的 `goal/change` | 宿主侧事件 |
| 会话标题 | `ctx.sessionTitle.get(session).title` | 宿主服务 |
| 自己起 HTTP 路由 | `ctx.webServer.register({ kind: 'prefix', path })` | 宿主服务 |
| 读/改设置、领取待办、请示音效、读托盘队列 | 插件自己的 `/settings`、`/pending`、`/decide`、`/inbox`、`/sound`、`/tray` 路由 | 插件内 |
| 设置面板 | `plugins.bundle.config`、`settings.section`、`settings.section.icon` | 客户端槽位 |
| 当前在看哪个会话 | `conversation.session.header.utilities`（session 作用域槽位，注入 `sessionId`） | 客户端槽位 |
| 从通知答题/审批 | `uiSession.sessionStatus` 快照里的 `pendingInteraction`，调 `pending.answer(...)` | 客户端服务 |
| 点通知跳回会话 | `ctx.uiWorkspace.openSession(sessionId)` | 客户端服务 |

## 平台

| 平台 | 状态 | 能力 |
| --- | --- | --- |
| Windows 10 / 11 | ✅ 完整 | WinRT Toast（独立 AUMID `com.deepseek.dsh.session-toast`、三行文字 + 最多 3 个按钮）、MCI 播 mp3/wav（含音量）、`FlashWindowEx` 任务栏闪烁、自有 `INotificationActivationCallback` COM 激活器（`toast-activator.ps1`，HKCU 注册 `CustomActivator`，接收正文与按钮的 `background` 激活并原子写入点击文件；正文点击按 `FocusPid` 找到 DSH 主窗口，最小化/隐藏时恢复并用 `SetForegroundWindow` 切到前台后再拉起 `dsh://open`，Win10 若操作中心占前台会先收起它并短暂重试；按钮点击不抬窗口）；旧 `dsh-session-toast:` 协议与 `launch.vbs` 保留作唤醒与兼容。悬停系统托盘图标看未处理通知（WinForms + UI Automation（Windows 11）/ MSAA（Windows 10 经典通知区域工具栏）助手，首次用系统自带 .NET Framework 4 `csc.exe` 编译到 `%DSH_HOME%\session-toast\tray-hover\`），有未处理通知时用 `Shell_NotifyIconW(NIM_MODIFY)` 在原托盘项上交替设置原图标与透明 HICON，让图标本身约每秒闪烁一次，清空、静音或退出后恢复原图标。 |
| macOS 14+ | 🧪 beta | 只做简单提醒：通知由页面用系统 `Notification` 显示、页面不在时退回 `osascript`；声音走 `/System/Library/Sounds/*.aiff` 与 `afplay`；**没有按钮、没有任务栏闪烁**。代码写完了、逻辑在 harness 里跑过，但没有在真 Mac 上验证过，功能可能不正常。 |
| Linux | ❌ 未实现 | 宿主本身能跑，但插件里的通知、音频、协议注册全是 Windows/macOS 的实现。 |

## 怎么自己验一遍

在一台装了目标 DSH 版本的机器上：

1. 装插件，重启或刷新页面，让宿主侧与页面侧的代码都是新的。
2. 打开 设置 → 弹窗提醒，把「会话完成时弹窗」打开，静音时段关掉，完成提示音选一个自带音效，点「试听」——能听到声音说明音频链路通。
3. 让它跑完一轮对话——右下角应出现三行通知（状态·标题 / 耗时·目录 / 结尾摘要）。
4. 触发一次提问（让 Agent 问你一个问题）——通知上应出现选项按钮，点一个，应用里的卡片应自动被作答。
5. 触发一次工具授权——通知上应有「允许一次 / 拒绝」两个按钮（和卡片一致）。
6. 让弹窗自己消失（等过 `toastSeconds`，此时通知中心里仍应保留这条通知）但先别回该会话：DSH 托盘图标应保持原大小和位置，图标本身以约 1 秒为周期闪烁（显示约半秒、透明约半秒，不出现外圈光环或右上角红点），然后鼠标移到 DSH 托盘图标上——应展开完整卡片并列出刚才的通知（不被旧尺寸裁切，卡片约 260 逻辑像素宽）。每行应只有彩色状态图标、状态词和会话标题，不再显示摘要/耗时等详情，也没有固定灰字类型列；整行是同一常规粗细的深色字体，状态词与标题不换行。短标题保持静止；长标题只在标题栏内左右来回滚动，图标、状态词和卡片宽度不动；一次显示 6 条，可用滚轮或右侧滚动条翻看。右下角应是一个紧凑的圆角「暂不处理」小按钮（不是横贯底部的灰条）：点它只停掉图标的闪烁，卡片不关闭、条目都还在，鼠标离开后再悬停仍能看到列表；随后等到新通知到达或已有通知更新时，图标才会重新闪烁（未更新且未新到时 1 秒后仍不闪）。先把 DSH 最小化或切到别的窗口后面，再点卡片里的一条，应跳回对应会话且 DSH 窗口同时恢复并来到前台；跳转成功或切回该会话后条目和提示都消失、图标恢复常亮，同时该会话在 Windows 通知中心里的记录也应被清掉。开关在 插件页面 →「悬停托盘图标显示未处理会话」。

第 4、5 步失败但第 3 步正常，通常是宿主的审计事件改名或审计覆盖范围变了；这时打开 `cordis.patch.yml` 里的 `debug: true`，日志会写到 `%TEMP%\dsh-session-toast.log`，里面每次 `notify` 都会打印它看到的事件与生成的文本。
