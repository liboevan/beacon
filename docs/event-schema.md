# 事件与数据格式

> English: [English version](event-schema.en.md)

这是 Beacon 两个部件之间的标准接口:hook 写入、挂件轮询的每会话 JSON 契约,
以及 hook 用来决定写入内容的那些 Claude Code hook 事件。三色灯如何由这些
状态归纳而来见 [`lamp-semantics.md`](lamp-semantics.md),下文引用的 `toast`
配置项详见 [`config.md`](config.md),项目整体概览见仓库根目录的
[`README.md`](../README.md)。

## 架构:两个部件,一份契约

Beacon 由两个各自独立的部件组成,它们共享**一份契约**:每个会话一个 JSON
文件。彼此从不直接调用。

```
Claude Code (WSL)                          Windows
┌─────────────────────┐                    ┌──────────────────────────┐
│ hook/beacon-hook.sh  │  写入 JSON 文件    │ windows/beacon-widget/   │
│ (UserPromptSubmit /  │ ─────────────────► │ beacon-widget.exe        │
│  Notification / Stop)│  每个 sid 一个文件 │ (WPF,每 1-2 秒轮询一次, │
└─────────────────────┘                    │  归纳为三盏灯)           │
                                            └──────────────────────────┘
Claude Code (原生 Windows)                  Windows(同一台机器)
┌─────────────────────┐                    ┌──────────────────────────┐
│ hook/beacon-hook.ps1 │  写入 JSON 文件    │ windows/beacon-widget/   │
│ (相同的 5 个事件)    │ ─────────────────► │ beacon-widget.exe        │
│                      │  每个 sid 一个文件 │ (同一个文件,同一个      │
└─────────────────────┘                    │  目录)                   │
        │                                   └──────────────────────────┘
        └─ 同时触发一条 Windows toast 通知(由配置项 "toast" 控制是否触发)
```

- **`hook/beacon-hook.sh`**——WSL 端的 hook。绑定到 Claude Code 的
  `UserPromptSubmit`、`Notification`、`Stop`、`SubagentStart`、
  `SubagentStop` 这几个 hook 事件。每次事件触发时,它都会对该会话的状态
  文件执行"读取-合并-写入",然后可选地通过 `powershell.exe` 互操作触发一条
  Windows toast 通知。
- **`hook/beacon-hook.ps1`**——原生 Windows 端的 hook。同样的五个事件、同样
  的读取-合并-写入逻辑、同样的 toast 触发条件——只是直接跑在 PowerShell 里,
  不需要经过 WSL/互操作这一步,因为 Claude Code 和 toast 相关 API 本来就在
  同一台机器上。具体如何与 `beacon-hook.sh` 保持行为一致,详见下文"两个
  hook 变体的对等关系"。
- **`windows/beacon-widget/`**——一个编译后的 C# WPF 应用
  (`beacon-widget.exe`)。它按计时器轮询会话状态目录,把每个会话文件归纳为
  三盏灯(红/黄/绿)+ 一行上下文标签——从不逐会话列出。详见
  [`lamp-semantics.md`](lamp-semantics.md)。无论是哪种 hook 变体在写入,
  挂件都原样复用,不做区分。

Claude Code 既可以跑在 WSL 里,也可以原生跑在 Windows 上(挂件无论哪种情况
都始终跑在 Windows 上)——两种情况下分别应该绑定哪种 hook 变体和
`settings.json`,详见 [`install.md`](install.md)"两种主机拓扑"一节。

## hook 消费的事件

hook(WSL 用 `hook/beacon-hook.sh`,原生 Windows 用 `hook/beacon-hook.ps1`——
见下文"两个 hook 变体的对等关系")绑定了五个 Claude Code hook 事件:

| 事件 | hook 读取的字段 | 用途 |
|-------|------------------------|----------|
| `UserPromptSubmit` | `hook_event_name`、`session_id`、`cwd`、`agent_type`、`prompt` | 开启一个回合:`main_turn = working`,`state = working`,`task` 取自 `prompt` 的前约 40 个字符 |
| `Notification` | `hook_event_name`、`session_id`、`cwd`、`agent_type`、`message` | 若子任务仍活跃则 `state = working`,否则为 `waiting`(需要你)——与 `Stop` 的计数判断逻辑一致 |
| `Stop` | `hook_event_name`、`session_id`、`cwd`、`agent_type`、`last_assistant_message` | 结束一个回合:`main_turn = ended`;若子任务仍活跃则 `state = working`,否则为 `waiting`。`msg` 取自 `last_assistant_message` 约 110 字符的片段 |
| `SubagentStart` | `hook_event_name`、`session_id`、`agent_id` | 把 `agent_id` 加入该主会话的活跃子任务集合;`state = working` |
| `SubagentStop` | `hook_event_name`、`session_id`、`agent_id`、`exit_reason` | 把 `agent_id` 从活跃子任务集合中移除;若这次移除让集合归零且主回合已结束,则 `state = bg_done`,否则为 `working` |

`session_id` 始终是**主**会话的 id,即便在 `SubagentStart`/`SubagentStop`
事件里也是如此——hook 正是靠这个来给自己的内部每会话记录建立索引(详见
[`lamp-semantics.md`](lamp-semantics.md)的状态机)。`SubagentStart`/
`SubagentStop` 载荷里的 `agent_type`/`cwd` 描述的是*子任务*本身,而不是父
会话,所以 hook 刻意不会用它们去覆盖 sid 文件的 `who`/`cwd` 字段(见
`beacon-hook.sh` 的 `write_sid()` 中的 `identity=False`)。

任何其他 `hook_event_name` 都会被静默忽略(绝不抛错契约:无论如何 hook
总是以退出码 0 结束)。

## Toast 通知(hook 的副作用)

除了写入 sid 文件之外,hook 还可以触发一条 Windows toast 通知(WinRT),
由 `toast` 配置项控制(读取自挂件所用的同一个 `config.json`——详见
[`config.md`](config.md)):

| `toast` 取值 | 行为 |
|----------------|------|
| `red`(默认) | 只在 `Notification` 事件上弹 toast(正是上文"hook 消费的事件"表格中描述其 sid 文件写入逻辑的那个事件——只要这个事件触发,不论它最终写入了哪个 `state`,toast 都会弹出) |
| `all`          | 在 `Notification` 和 `Stop` 上都弹 toast |
| `off`          | 从不弹 toast |

`UserPromptSubmit`、`SubagentStart`、`SubagentStop` 无论如何都不会弹 toast——
一个后台完成的 toast 提醒是一个合理的未来增强方向,目前尚未实现。

环境变量 `BEACON_TOAST`(`red`/`all`/`off`)会覆盖配置文件中的设置,便于
快速手动测试(见 [`install.md`](install.md)"手动测试"一节)。

hook 与挂件的加载器一样,容忍 `config.json` 中的 `//` 注释和尾随逗号(见
[`config.md`](config.md)),因此一份全新、未经改动、带完整注释的首次运行
文件会被立即正确识别——不必等到挂件自身的读-改-写流程先把注释剥离掉之后
才生效。

## 每会话 sid 文件(契约本身)

每个会话对应一个 JSON 文件,以 Claude Code 的 `session_id` 命名:

```
Windows 路径: C:\Users\<user>\.beacon\sessions\<sid>.json
从 WSL 访问:  /mnt/c/Users/<user>/.beacon/sessions/<sid>.json
```

Windows 用户名会在 hook 运行时动态解析(先用
`cmd.exe /c "echo %USERPROFILE%"`,失败则回退到
`powershell.exe -Command '$env:USERPROFILE'`,再不行用 `wslpath -u`)——
没有任何硬编码,解析结果会按运行缓存到
`${TMPDIR:-/tmp}/claude-beacon/winprofile.cache`,避免每次 hook 调用都要
新起一个 Windows 进程。原生 Windows 的 hook 完全不需要这套流程——详见
下文"两个 hook 变体的对等关系"。

```json
{
  "sid": "<session_id>",
  "who": "nikita #a1b2",
  "task": "traffic-light widget",
  "state": "working|waiting|bg_done",
  "ts": 1737000000,
  "cwd": "/home/dev/projects/myrepo",
  "msg": "optional last-assistant snippet"
}
```

| 字段 | 含义 |
|-------|------|
| `sid` | Claude Code 的 `session_id`——同时也是文件名(去掉 `.json`) |
| `who` | 如果 hook 载荷里有 `agent_type` 就用它,否则用仓库目录名(`cwd` 的最后一段路径);末尾会附加一个 `#<sid 最后 4 位>` 的区分符,让两个同名 agent 的会话依然能区分开来。只会由主会话事件(`UserPromptSubmit`/`Notification`/`Stop`)设置——`SubagentStart`/`SubagentStop` 从不会覆盖它 |
| `task` | 最近一次用户提示词的前约 40 个字符(只有 `UserPromptSubmit` 携带 `prompt`;其他每个事件都保留文件里原有的 `task`) |
| `state` | `working` / `waiting` / `bg_done` 三者之一——完整转换表见 [`lamp-semantics.md`](lamp-semantics.md) |
| `ts` | 最后一次写入的 Unix 秒数——挂件用它来判断年龄/是否过期(`stale_minutes`、`drop_minutes`、`done_blink_seconds`) |
| `cwd` | 主会话的工作目录,取自 hook 载荷。与 `who` 遵循同样的"只有主会话事件才会设置"规则 |
| `msg` | 可选。在 `Stop` 时填入 `last_assistant_message` 约 110 字符的片段。其他每个事件都不会改动它,因此它始终反映最近一个已完成回合的内容 |

hook 通过"先写临时文件,再 rename"(在同一文件系统上是原子操作)的方式写
每个文件,因此挂件轮询时永远不会读到一个写了一半的文件——即便读到一个
格式错误的文件,也只会被当作"这一轮跳过,下一轮再试",绝不会导致崩溃。
挂件从不写这些文件,只读取它们(`SessionRecord.cs`/`SessionStore.cs`)。

**绝不抛错契约**:每一次文件系统写入、每一次子进程调用,以及整条 JSON
解析/合并/写入的路径都被包裹起来,失败时静默处理。脚本总是以退出码 `0`
结束。如果 Windows 互操作不可达(例如 `PATH` 里没有 `cmd.exe`/
`powershell.exe`,或者用户目录解析不出来),hook 只会跳过这次事件的 sid
文件写入和/或 toast 通知——它从不会阻塞或打断一个 Claude Code 回合。

## hook 内部记录(不属于挂件契约的一部分)

除了上面的 sid 文件之外,hook 还为自己维护了一份小型的每会话追踪文件——
挂件从不读取它:

```
${TMPDIR:-/tmp}/claude-beacon/agents/<sid>.json
```

```json
{"main_turn": "working|ended", "agents": ["agentId1", "agentId2"], "anon": 0}
```

- `main_turn`——由 `UserPromptSubmit`/`Stop` 设置(详见
  [`lamp-semantics.md`](lamp-semantics.md))。
- `agents`——活跃子任务 id 的集合,来自 `SubagentStart`/`SubagentStop`。
- `anon`——一个兜底计数器,用于处理没有携带 `agent_id` 的 `SubagentStart`/
  `SubagentStop` 事件(尽力而为;绝不会让计数变成负数)。

对这个文件的读写都由一把基于 `flock` 的排它锁保护(`agents/<sid>.lock`),
这样一连串近乎同时发生的 `SubagentStart`/`SubagentStop` 调用就不会在加减
计数时发生竞态丢失。

两个 hook 变体还会把每个事件的原始载荷追加写入一份共享日志:
`${TMPDIR:-/tmp}/claude-beacon/debug.log`(WSL)/
`%TEMP%\claude-beacon\debug.log`(原生 Windows)——无论 sid 文件写入或 toast
是否成功,每个载荷都会记一行。

## 两个 hook 变体的对等关系

`hook/beacon-hook.sh`(WSL)和 `hook/beacon-hook.ps1`(原生 Windows)都完整
实现了上面的全部事件集合和状态机——同样的 5 个事件、同样的
`working`/`waiting`/`bg_done` 三态、同样的转换表、同样的 `main_turn` + 活跃
子任务计数记录、同样的绝不抛错保证。以下是两者在实现机制上(而非行为上)
必然不同的几处说明:

| 关注点 | `beacon-hook.sh`(bash) | `beacon-hook.ps1`(PowerShell) |
|---------|-------------------------|----------------------------------|
| 读取 hook 载荷 | 从标准输入 | `[Console]::In.ReadToEnd()` |
| 解析 `C:\Users\<user>\...` | 依次尝试 `cmd.exe`/`powershell.exe`/`wslpath`,缓存到 `${TMPDIR}/claude-beacon/winprofile.cache` | 直接使用 `$env:USERPROFILE`——不需要跨系统解析,本来就已经在 Windows 上 |
| sid 文件写入位置 | `/mnt/c/Users/<user>/.beacon/sessions/<sid>.json` | `%USERPROFILE%\.beacon\sessions\<sid>.json`——与挂件轮询的是同一个文件、同一个目录 |
| `who` 判别逻辑 | `agent_type` 或仓库目录名 + `#<sid 最后 4 位>` | 逻辑完全相同,同样的载荷会得到逐字节相同的结果 |
| 每会话内部记录(`main_turn` + 活跃子任务集合) | `${TMPDIR}/claude-beacon/agents/<sid>.json` 下的 JSON 文件 | 相同的结构,相同的位置,只是在 `$env:TEMP\claude-beacon\agents\<sid>.json` 下 |
| 对该记录文件的跨进程锁 | 对 `agents/<sid>.lock` 使用 `flock` | 一个命名的、跨进程的 `System.Threading.Mutex`(`Global\BeaconAgentState_<sid>`)——原生 Windows 上等价的排它锁保证 |
| sid 文件的原子写入 | 临时文件 + `os.replace` | 临时文件 + `Move-Item -Force`——同样的"同一文件系统内 rename"保证 |
| Toast | 通过 shell 调用 `powershell.exe` 执行 WinRT toast 代码块 | 同样的 WinRT toast XML,进程内直接调用(不需要 shell 调用)——同样的 `toast` 配置判断,同样的 `BEACON_TOAST` 环境变量覆盖 |
| 调试日志 | `${TMPDIR:-/tmp}/claude-beacon/debug.log` | `$env:TEMP\claude-beacon\debug.log`——同样的"每行一个原始载荷"格式 |

`hook/beacon-hook.ps1` 通过 `windows/install-hook.ps1`(见
[`install.md`](install.md))绑定,而不是 `hook/install.sh`——后者面向的是
WSL 的 `settings.json`,前者面向的才是 Windows 自身的。
</content>
