# 安装

> English: [English version](install.en.md)

如何构建挂件、把 hook 接入 Claude Code,涵盖两种主机拓扑,以及手动测试和
仓库目录结构。hook 实现的状态机见 [`lamp-semantics.md`](lamp-semantics.md),
JSON 契约见 [`event-schema.md`](event-schema.md),每一个挂件/hook 配置项见
[`config.md`](config.md),项目整体概览见仓库根目录的
[`README.md`](../README.md)。

Beacon 的构建过程**不会**自动运行任何安装脚本,也**不会**触碰
`~/.claude/settings.json`(不论 WSL 还是 Windows)或你可能已经绑定在那里的
任何其他 hook。以下所有操作都是手动/自愿进行的。

## 两种主机拓扑

相对于挂件(它始终跑在 Windows 上),Claude Code 可以运行在两种不同的位置。
选择与*你自己*的 Claude Code 进程实际运行位置匹配的安装路径——这就是决定
绑定哪种 hook 变体、绑定到哪个 `settings.json` 的"开关":

| 拓扑 | Claude Code 运行在 | Hook 脚本 | 绑定位置 | 状态写入位置 |
|----------|---------------------|-------------|----------|-------------------|
| **WSL** | WSL(Linux) | `hook/beacon-hook.sh`(bash) | WSL 的 `~/.claude/settings.json` | `/mnt/c/Users/<user>/.beacon/sessions/` |
| **原生 Windows** | 直接在 Windows 上,不经过 WSL | `hook/beacon-hook.ps1`(PowerShell) | Windows 自己的 `%USERPROFILE%\.claude\settings.json` | 本机的 `%USERPROFILE%\.beacon\sessions\` |

两种 hook 变体共享完全相同的每会话 JSON 契约、相同的 5 事件状态机
(`UserPromptSubmit` / `Notification` / `Stop` / `SubagentStart` /
`SubagentStop`)、相同的 `who`/`task` 判定逻辑和 toast 触发条件(见
[`event-schema.md`](event-schema.md))——它们是同一套行为的两种实现,而
不是两个不同的功能。挂件(`windows/beacon-widget/`)并不关心、也不需要知道
是哪种拓扑写入了某个会话文件;它只是轮询会话目录,这也是两种变体最终都
收敛到同一种目录结构的原因。

## 前置条件

- **Windows 一侧(两种拓扑都需要)**:只需要 Windows 10/11 来*运行*挂件——
  没有别的要求。文档中说明的构建方式(Docker 容器,自包含发布)会把 .NET
  运行时一并打包进 exe,所以运行它的机器**不需要**安装 .NET 8 Desktop
  Runtime。(只有本地 `dotnet build` 这个兜底方案——见下文"挂件端"——才需要
  运行机器上装有 Desktop Runtime、构建机器上装有 .NET 8 SDK。)
- **构建机器**:需要 Docker(如果从 WSL 构建,需要开启 WSL 集成的 Docker
  Desktop)——不需要本机安装 .NET SDK。详见下文"挂件端"。
- **仅 WSL 拓扑**:WSL 里需要能访问到 `python3`(`hook/beacon-hook.sh` 以及
  `hook/install.sh`/`hook/uninstall.sh` 用它来处理 JSON),并且需要能从
  WSL 访问到 `cmd.exe`/`powershell.exe`(标准的 WSL↔Windows 互操作,默认
  开启)。
- **仅原生 Windows 拓扑**:除了上面 Windows 一侧的前置条件外不需要别的——
  `hook/beacon-hook.ps1` 和 `windows/install-hook.ps1` 都是纯 PowerShell,
  不需要额外的解释器。

## 安装(手动——这里的一切都不会自动运行)

选择与 Claude Code 实际运行位置匹配的路径(见上文"两种主机拓扑")。对每
条路径而言,**手动粘贴**都是首选、推荐的方式——它是最透明的方式,能让你
清楚看到 `settings.json` 里究竟被添加了什么。同时也提供了一个合并式安装
脚本,作为可选的一键式替代方案。

### 路径 A——Claude Code 跑在 WSL 里

**设置 hook(手动——推荐方式):**

打开 `~/.claude/settings.json`(如果还不存在,先创建为 `{}`),添加下面
这段配置。如果你已经有一个 `"hooks"` 键,请**追加**到对应事件已有的数组
里——不要替换整个 `"hooks"` 对象,除非你确实想移除某个已有绑定,否则也
不要删掉它(见下文"toast 通知与其他绑定在这些事件上的 hook")。

```json
{
  "hooks": {
    "UserPromptSubmit": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/hook/beacon-hook.sh" } ] }
    ],
    "Notification": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/hook/beacon-hook.sh" } ] }
    ],
    "Stop": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/hook/beacon-hook.sh" } ] }
    ]
  }
}
```

(把路径换成你克隆本仓库后 `hook/beacon-hook.sh` 的绝对路径。)重启/重新
加载你的 Claude Code 会话以生效。

如果你已经有另一个绑定在这三个事件上的、会触发通知/toast 的 hook,请在
确认 Beacon 正常工作之后移除那条绑定——否则你会同时收到两份 toast。

**……或者使用安装脚本(可选):**

```bash
# 建议先审查一遍脚本内容,然后执行:
bash /path/to/beacon/hook/install.sh
```

如果 `~/.claude` 不存在会先创建它(以及一个空的 `settings.json`),会先
备份任何已存在的 `~/.claude/settings.json`(在旁边生成一份带时间戳的
`.beacon-backup-<ts>` 副本),然后**合并**一条新的 hook 绑定,把本仓库的
`hook/beacon-hook.sh`(绝对路径)绑定到同样的三个事件上,做法与手动粘贴
完全一致。它**不会**清空该事件上已有的内容:任何已经绑定在那里的其他 hook
都会被完整保留,`settings.json` 里的其他每个键也是如此。它是幂等的——
重复运行会通过脚本路径识别出 Beacon 自己的绑定并跳过,不会堆叠出重复条目。
如果在这三个事件的任意一个上检测到已有的非 Beacon 绑定,脚本会打印警告,
并且**不会**去改动它。

**卸载(WSL 主机,如果你用的是安装脚本):**

```bash
bash /path/to/beacon/hook/uninstall.sh
```

先备份 `settings.json`,然后*只*移除这三个事件里属于 Beacon 的命令条目
(其他内容——任何其他 hook、其他键——都保持不变),并且作为附带操作,尽力
移除 Windows 登录启动快捷方式(通过 `powershell.exe` 互操作——如果互操作
不可达,也绝不会让脚本失败)。可逆:重新运行 `hook/install.sh`(以及
`windows/install.ps1`)即可恢复。(如果你是手动设置的 hook,自己删掉那段
配置即可。)

**挂件端(Windows)**——与路径 B 的挂件步骤相同,见下文。

### 路径 B——Claude Code 原生跑在 Windows 上(不经过 WSL)

**设置 hook(手动——推荐方式):**

打开 `%USERPROFILE%\.claude\settings.json`(如果还不存在,先创建为 `{}`),
添加下面这段配置。规则与路径 A 相同:如果你已经有一个 `"hooks"` 键,请
**追加**到每个事件已有的数组里——不要替换整个对象,除非你确实想移除某个
已有绑定,否则也不要删掉它。

```json
{
  "hooks": {
    "UserPromptSubmit": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\hook\\beacon-hook.ps1\"" } ] }
    ],
    "Notification": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\hook\\beacon-hook.ps1\"" } ] }
    ],
    "Stop": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\hook\\beacon-hook.ps1\"" } ] }
    ]
  }
}
```

(把路径换成你克隆本仓库的实际位置。)重启/重新加载你的 Claude Code 会话
以生效。与路径 A 一样,一旦确认 Beacon 正常工作,就移除这三个事件上任何
旧的、会触发通知/toast 的 hook 绑定,以避免收到两份 toast。

**……或者使用安装脚本(可选):**

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\path\to\beacon\windows\install-hook.ps1"
```

与上面的 `hook/install.sh` 提供同样的合并/备份/幂等保证,但目标是 Windows
自己的 `%USERPROFILE%\.claude\settings.json`,绑定的是 `hook/beacon-hook.ps1`
(通过上面展示的同一条
`powershell.exe -NoProfile -ExecutionPolicy Bypass -File "...\beacon-hook.ps1"`
命令)。同样会检测并警告已有的绑定,同样保证"绝不改动其他任何键"。

**卸载(原生 Windows 主机,如果你用的是安装脚本):**

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\path\to\beacon\windows\uninstall.ps1"
```

一个脚本同时撤销 `windows/install-hook.ps1`(只移除 Beacon 的 hook 条目,
先备份 settings.json)和 `windows/install.ps1`(移除启动快捷方式)在这台
主机上做的改动。可逆:重新运行两个安装脚本即可恢复。(如果你是手动设置的
hook,自己删掉那段配置即可。)

**挂件端**——与下文相同;挂件与拓扑无关(不论 Claude Code 跑在哪里,它
始终跑在 Windows 上)。

### 挂件端(两条路径都适用——Windows)

**在 Docker 里一次性构建(首选、推荐方式)**——不需要本机装 .NET SDK,
可以从 WSL 或 Linux 上、装有 Docker(开启了 WSL 集成的 Docker Desktop)的
环境执行:

```bash
cd /path/to/beacon
./build-widget.sh
```

这会运行 `windows/beacon-widget/Dockerfile`(基于
`mcr.microsoft.com/dotnet/sdk:8.0` 构建),在容器内执行一次自包含的单文件
`win-x64` 发布:

```
dotnet publish beacon-widget.csproj -c Release -r win-x64 --self-contained true \
  -p:EnableWindowsTargeting=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o /out
```

(`EnableWindowsTargeting=true` 正是让基于 Linux 的 SDK 镜像能够交叉编译
一个 `net8.0-windows` WPF 项目的关键——WPF 的构建目标通常会拒绝在
Windows 之外加载。)脚本会把构建产物提取到
`windows/beacon-widget/publish/beacon-widget.exe`——单个文件,约 150MB,
自包含(把自己的 .NET 运行时打包在内——运行它的机器**不需要**装 .NET SDK,
也**不需要**装 .NET Desktop Runtime),并且带有 `beacon.ico` 作为 exe
自身的文件图标(csproj 里的 `ApplicationIcon`)以及运行中 WPF 窗口的
`Icon`(标题栏 / Alt-Tab / 任务栏缩略图——见 `MainWindow.LoadAppIcon()`),
以及 `app.manifest` 里 Per-Monitor-V2 高 DPI 声明(csproj 里的
`ApplicationManifest`——见 [`lamp-semantics.md`](lamp-semantics.md)"高
DPI")。每次构建的预期结果:干净构建通过,在 Windows 上以单一稳定进程启动
(`Get-Process` 显示 `Responding: True`),持有单实例互斥锁保护(第二次
启动会立即退出,不会产生重复进程),灯排在任何显示缩放比例下都能正确渲染。
每次改动 csproj 或应用源码之后,请按下文"手动测试"重新做一次交互式验证。

**运行它**——直接启动 exe 即可,不需要 PowerShell 包装,也不需要设置
执行策略:

```powershell
& "C:\path\to\beacon\windows\beacon-widget\publish\beacon-widget.exe"
```

(按需调整路径——从 WSL 看,这个仓库在 Windows 一侧可见的路径会在
`\\wsl$\...`/`\\wsl.localhost\...` 之下,或者你克隆/复制到的其他位置;
这个 exe 从 UNC 路径运行也没问题。)单实例保护意味着在已有一个实例运行时
再次执行这个命令是无害的——第二个进程会立即退出。

**改为本地构建(兜底方案,构建机器需要 .NET 8 SDK,运行机器需要 .NET 8
Desktop Runtime)**:

```powershell
cd "C:\path\to\beacon\windows\beacon-widget"
dotnet build -c Release
```

这会生成
`windows\beacon-widget\bin\Release\net8.0-windows\beacon-widget.exe`,一个
依赖框架的 Windows 可执行文件(需要运行它的机器上已经装好 Desktop
Runtime)。只提交源码 + `.csproj`/`.manifest`,永远不要提交
`bin`/`obj`/`publish` 构建产物(已在 `.gitignore` 中排除)。

如果想让它随登录自动启动:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\path\to\beacon\windows\install.ps1"
```

这会在你的启动文件夹里放一个快捷方式
(`%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Beacon.lnk`),
直接指向已构建好的 exe。重复运行安装脚本会覆盖同一个快捷方式,而不是
再叠加一个;如果你还没构建 exe,它会报出清晰的错误信息。卸载可以用
`windows\uninstall.ps1`(同时会清理 hook 绑定,如果有的话——见上文),
或者直接删掉那一个 `.lnk` 文件。

### toast 通知与其他绑定在这些事件上的 hook

Beacon 的 hook(不论哪种变体)会自行触发一条 Windows toast 通知(见
[`event-schema.md`](event-schema.md)"Toast 通知(hook 的副作用)")。如果
你已经有另一个绑定在 `UserPromptSubmit` / `Notification` / `Stop` 上的、
会触发通知/toast 的 hook,加上 Beacon 之后你会同时收到两份——移除你不想
要的那一份即可。无论是手动粘贴还是任一安装脚本,都不会触碰这些事件上
已经存在的绑定——那是你自己在 `settings.json` 里要做的决定。

## 手动测试(不需要安装脚本)

**挂件,无头模式(不需要 GUI):** 这个 exe 支持一种 `--selftest` 模式,
针对一个会话文件目录运行与实际 GUI 完全相同的 归纳/优先级/衰减 逻辑,并
把结果以 JSON 形式打印出来——没有窗口,没有 Dispatcher:

使用一个**临时的草稿目录**,绝不要用你真实的 `~/.beacon/sessions`——
`--selftest` 要求显式传入一个目录参数,正是为了让一次测试运行永远不会
碰到(或从中删除文件)你真正的 hook/挂件对所依赖的那个真实会话目录:

```powershell
$testDir = Join-Path $env:TEMP 'beacon-selftest'
mkdir -Force $testDir
@'
{"sid":"test1234","who":"nikita","task":"traffic-light widget","state":"waiting","ts":1737000000,"cwd":"/home/dev/projects/myrepo","msg":""}
'@ | Set-Content (Join-Path $testDir 'test1234.json')

& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest $testDir --now 1737000000
# {"red":"blink","amber":"off","green":"off","context":"nikita — traffic-light widget","session_count":1}

Remove-Item $testDir -Recurse -Force
```

传入 `--now <unixSeconds>` 可以把归纳计算固定到某个具体时刻(便于确定性地
演练 闪烁/常亮/衰减 窗口,而不用干等挂钟时间——上面的例子把它固定到与
测试数据本身的 `ts` 一致),传入 `--config <path>` 可以指向一份草稿配置
而不是真实配置。`--delete` 会让本次运行真正去清理 `drop_minutes` 过期的
文件(在 selftest 模式下默认关闭,这样一次验证运行绝不会意外改动真实的
会话目录)。不加 `--selftest` 运行即可看到真正的 GUI。

**挂件,无头模式,虚拟桌面固定自测:**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest-pin
# {"simulated_failure_returned_false":true,"real_attempt_pinned":false,"process_still_alive":true}
```

这会强制让固定逻辑失败(模拟例如未来某次会破坏它的 Windows 更新),然后
确认这次失败被完全吞掉——调用返回 `false` 而不是抛出异常,进程无论如何
都会走到 `Main` 的末尾并干净退出。`real_attempt_pinned` 的值本来就会因
主机而异(Windows 版本、这个未文档化的接口是否存在),打印出来只是为了
可见性,并不作为通过/失败的判定信号——真正的通过/失败信号只看这次模拟
失败是否被完全兜住。这个功能验证的是
[`lamp-semantics.md`](lamp-semantics.md)"固定到所有虚拟桌面"一节。

**挂件,GUI:**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe"
```

(如果你是通过本地 `dotnet build` 兜底方案而不是 `build-widget.sh` 构建的,
路径则是
`.\windows\beacon-widget\bin\Release\net8.0-windows\beacon-widget.exe`——
见上文"挂件端"。)

**hook,干跑测试(不需要 Windows 互操作即可检查逻辑):**

```bash
echo '{"hook_event_name":"UserPromptSubmit","session_id":"abc123def456","cwd":"/home/dev/projects/myrepo","agent_type":"nikita","prompt":"build the beacon traffic light widget"}' \
  | BEACON_TOAST=off bash hook/beacon-hook.sh
```

这会写入/更新 `<profile>\.beacon\sessions\abc123def456.json`(状态为
`working`),并且不会触发任何 toast(`BEACON_TOAST=off` 会覆盖配置里的
设置,仅对这一次测试运行生效)。可以接着尝试:

- 一个 `Notification` 载荷(如果该会话的 `main_turn` 仍是 `working`——
  也就是一次真正的回合中输入/权限请求——`state` 会变为 `waiting`,无论
  子任务是否活跃都始终显示红灯;否则,一旦 `main_turn` 已经 `ended`,
  `state` 会变为 `waiting`,除非子任务仍在活跃,此时 `state` 会保持
  `working`——或者,如果该会话已经是 `bg_done`,`state` 会完全保持不变,
  这样一个后台完成信号就能扛过一次空闲通知)。
- 一个带有 `"last_assistant_message"` 字段的 `Stop` 载荷(如果没有子任务
  活跃,`state` 会变为 `waiting`,否则保持 `working`;`msg` 会被填入)。
- 一个带有 `"agent_id"` 字段的 `SubagentStart` 载荷(`state` 会变为
  `working`),接着一个带相同 `agent_id` 的 `SubagentStop` 载荷(如果主
  回合已经结束、且这是最后一个活跃子任务,`state` 会变为 `bg_done`,否则
  保持 `working`)。

……借此观察读-合并-写流程如何在所有事件之间保留 `task`,以及
[`lamp-semantics.md`](lamp-semantics.md)中的完整转换表如何逐步演出。可以
查看 `${TMPDIR:-/tmp}/claude-beacon/debug.log` 获取 hook 收到的每个原始
载荷的日志,以及在真正触发 toast 时查看
`${TMPDIR:-/tmp}/claude-beacon/ps.log` 获取 toast 子进程的输出。

**原生 Windows hook,干跑测试**(思路相同,不涉及 WSL):

```powershell
'{"hook_event_name":"UserPromptSubmit","session_id":"abc123def456","cwd":"C:\repos\helm","agent_type":"nikita","prompt":"build the beacon traffic light widget"}' |
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File hook\beacon-hook.ps1
```

(先设置 `$env:BEACON_TOAST = "off"` 以抑制这次测试运行的 toast。)会写入/
更新 `%USERPROFILE%\.beacon\sessions\abc123def456.json`。接着可以尝试
`Notification`/`Stop`/`SubagentStart`/`SubagentStop` 载荷(与上面 bash 示例
相同的形状),观察完全相同的 `working`/`waiting`/`bg_done` 转换表演出。
可以查看 `%TEMP%\claude-beacon\debug.log` 获取原始的每载荷日志。

**安装脚本干跑测试(不触碰你真实的 settings.json):** `hook/install.sh`/
`hook/uninstall.sh` 以及 `windows/install-hook.ps1`/`windows/uninstall.ps1`
都支持一个 `CLAUDE_SETTINGS_FILE`(bash)/`$env:CLAUDE_SETTINGS_FILE`
(PowerShell)环境变量覆盖,你可以借此指向一份草稿 JSON 文件而不是你真实的
`~/.claude/settings.json`,安全地观察 合并/幂等/警告/移除 这些行为。

## 仓库目录结构

```
beacon/
├── README.md / README.en.md     项目概览 + 文档索引
├── beacon.config.example.json   %USERPROFILE%\.beacon\config.json 的完整带注释 JSONC 模板 -- 每个键都在其默认值,与 BeaconConfig.ConfigTemplateJson 生成自同一个源头(见 docs/config.md)
├── .gitignore
├── build-widget.sh              一键式 Docker 构建 -> windows/beacon-widget/publish/beacon-widget.exe
├── docs/
│   ├── lamp-semantics.md / .en.md   权威规范:三盏灯、每会话状态机、挂件渲染/效果、完整示例
│   ├── config.md / .en.md           配置项参考
│   ├── install.md / .en.md          本文档:两种拓扑、前置条件、安装/卸载、挂件构建、手动测试、仓库目录结构
│   └── event-schema.md / .en.md     权威的每会话 JSON 契约 + 填充它的 hook 事件
├── hook/
│   ├── beacon-hook.sh            WSL 端的 hook
│   ├── beacon-hook.ps1           原生 Windows 端的 hook -- 与 beacon-hook.sh 完全对等
│   ├── install.sh                把 Beacon 合并进 WSL 的 settings.json(不会自动运行)
│   └── uninstall.sh              从 WSL 的 settings.json 中移除 Beacon + 附带清理启动快捷方式(不会自动运行)
└── windows/
    ├── beacon-widget/             挂件:编译型 C# WPF 应用(源码,非二进制)
    │   ├── beacon-widget.csproj  ApplicationIcon + 内嵌的 beacon.ico 资源 + ApplicationManifest
    │   ├── app.manifest           Per-Monitor-V2 高 DPI 感知声明(见 docs/lamp-semantics.md"高 DPI")
    │   ├── beacon.ico             应用图标 -- exe/任务栏/Alt-Tab/标题栏(见上文"挂件端")
    │   ├── Dockerfile              容器化的自包含单文件 win-x64 发布构建(见上文"挂件端")
    │   ├── .dockerignore
    │   ├── Program.cs             入口点、单实例互斥锁、--selftest 无头模式
    │   ├── MainWindow.cs          三色灯 WPF 窗口、轮询/闪烁计时器、防抖接线、设置菜单、mode/working-effect/background-opacity/border/off-style 的应用、窗口位置持久化
    │   ├── TrayIcon.cs             系统托盘呈现:按 tray_style 分为 combined(一个迷你三色灯图标)或 separate(3 个独立的全尺寸单灯图标)-- 使用原始 Shell_NotifyIcon P/Invoke,而非 System.Windows.Forms;共享设置菜单,在任意图标上都会在经过 DPI 校正的光标位置打开;灯背后有深色外壳衬底 + 镶边,让灭灯在任何任务栏颜色下都清晰可辨
    │   ├── LampReducer.cs         纯归纳函数:会话 + 当前时间 + 配置 -> 三盏灯的状态 + 标签(依据 working/waiting/bg_done 判断)
    │   ├── SessionStore.cs        读取/解析会话文件,执行 drop_minutes 清理
    │   ├── BeaconConfig.cs        config.json 加载器(容忍注释/尾随逗号),含默认值 + mode/working_effect/background_opacity/border/off_style/窗口位置 + ConfigTemplateJson(带注释模板的唯一权威副本,也以 beacon.config.example.json 的形式提供)+ EnsureConfigFileExists()(首次运行模板写入)+ SaveMode()/SaveWindowPosition() 写入器 + Darken()(off_style="tinted" 的颜色计算)
    │   ├── SessionRecord.cs       每会话 JSON 的形状(见 docs/event-schema.md"契约")
    │   ├── Debouncer.cs           通用的最短保持时间辅助类
    │   ├── VirtualDesktopPin.cs   尽力而为的"固定到所有虚拟桌面"实现(未文档化的 COM,完全隔离 -- 绝不会阻塞/让挂件崩溃;见 docs/lamp-semantics.md"固定到所有虚拟桌面")
    │   └── publish/                构建产物(已在 git 中忽略) -- beacon-widget.exe 落在这里
    ├── install.ps1                挂件登录启动快捷方式创建器,指向已构建的 exe(不会自动运行)
    ├── install-hook.ps1           把 Beacon 合并进 Windows 的 settings.json,原生拓扑专用(不会自动运行)
    └── uninstall.ps1              移除 Beacon 在 Windows settings.json 中的条目 + 启动快捷方式(不会自动运行)
```

## 构建/安装相关的设计决策

- **命名方案:`beacon-<角色>.<扩展名>`。** 主干部分标识角色(`hook` 或
  `widget`),扩展名标识平台(`.sh` 对应 bash/WSL,`.ps1` 对应
  PowerShell,`.exe` 对应编译后的挂件)。因此有
  `hook/beacon-hook.sh`、`hook/beacon-hook.ps1`,以及
  `windows/beacon-widget/` 构建出 `beacon-widget.exe`——所有变体共用同一套
  命名主干。
- **hook 接入以"文档化手动方式"为先,安装脚本是可选补充。** 上文"安装"
  一节里的首选路径是把 hook 的 JSON 代码块直接粘贴进 `settings.json`;
  合并式安装脚本(`hook/install.sh`、`windows/install-hook.ps1`)作为次要
  的、可选的一键式替代方案保留。理由:让整个设置过程保持透明和简单——你
  (或者你在指挥的一个 AI)能看到、也能编辑究竟往你自己的 `settings.json`
  里添加了什么,而不是把这件事交给一个脚本在看不见的地方完成。
- **挂件是一个编译型 C# WPF 应用。** `Main` 上的 `[STAThread]` 无论以何种
  方式启动都会固定 COM 单元状态;原生的 `.exe` 从 UNC 路径运行也很干净;
  一个命名的 OS 互斥体(`Global\BeaconWidgetSingleInstance`)提供了真正
  的单实例保护。这是一次性的 Docker(或本地 `dotnet build`)步骤(见上文
  "挂件端"),换来的是"干净启动、并且始终作为唯一一个进程存在"。
- **容器化、自包含的构建——本机零 .NET 依赖。** 挂件通过容器
  (`windows/beacon-widget/Dockerfile` + `build-widget.sh`)基于
  `mcr.microsoft.com/dotnet/sdk:8.0` 构建,以 `EnableWindowsTargeting=true`
  (让 Linux 版 SDK 镜像能够交叉编译 `net8.0-windows` WPF 项目的开关)和
  `PublishSingleFile=true`(一个可双击的 exe,而不是一个装了约 190 个文件
  的自包含文件夹)发布自包含的 `win-x64`。最终效果:构建机器不需要装
  .NET SDK,运行 exe 的机器不需要装 .NET Desktop Runtime——构建只需要
  Docker,运行则什么都不需要。本地 `dotnet build` 依然作为文档化的兜底
  方案保留(依赖框架——构建需要 SDK,运行需要 Desktop Runtime)。
- **Per-Monitor-V2 高 DPI 感知(`app.manifest`)。** 如果没有显式声明清单,
  .NET 上的 WPF 应用会退回到系统级 DPI 感知,这会让 Windows 按显示器的
  实际缩放比例做位图拉伸,而不是让 WPF 原生按该比例渲染——可见的症状是
  渲染发虚/模糊,而这种拉伸带来的舍入误差正是灯排这类紧密排列的元素在
  非 100% 缩放比例下可能出现错位的原因。`app.manifest` 显式声明了
  `PerMonitorV2`(通过 csproj 里的 `ApplicationManifest` 接入),因此挂件
  无论在哪种显示缩放比例下都能保持清晰渲染和正确布局。
</content>
