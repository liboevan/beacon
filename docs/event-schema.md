# 事件与数据格式

> English: [English version](event-schema.en.md)

这是 Beacon 两个部件之间的标准接口:hook 写入、挂件轮询的每会话 JSON 契约,
以及 hook 用来决定写入内容的那些 Claude Code hook 事件。三色灯如何由这些
状态归纳而来见 [`lamp-semantics.md`](lamp-semantics.md),下文引用的 `toast`
配置项详见 [`config.md`](config.md),项目整体概览见仓库根目录的
[`README.md`](../README.md)。

> **v2 Phase 1(已在 `v2-phase1` 分支实现,见 [`serve.md`](serve.md)):**
> 这份契约现在还有第三个消费者——`beacon-serve`(只读 HTTP,把某台生产者主机
> 的 sessions 目录暴露给挂件的多 `sources` 消费者)。契约本身没有变,只是
> 新增了 `source`/`host` 两个字段(见下文"每会话 sid 文件(契约本身)"),
> 且 hook 写入 sid 文件的位置默认从跨文件系统的 Windows 挂载点改为了生产者
> 主机自己的本地目录——见下文"sid 文件写入位置(`BEACON_TRANSPORT`)"。

## 架构:两个部件,一份契约

Beacon 由两个各自独立的部件组成,它们共享**一份契约**:每个会话一个 JSON
文件。彼此从不直接调用。

```
Claude Code (WSL)                              Windows
┌─────────────────────────┐                    ┌──────────────────────────┐
│ adapters/claude/hook.sh  │  写入 JSON 文件    │ windows/beacon-widget/   │
│ (UserPromptSubmit /      │ ─────────────────► │ beacon-widget.exe        │
│  Notification / Stop /   │  每个 sid 一个文件 │ (WPF,每 1-2 秒轮询一次, │
│  SubagentStart/Stop /    │                    │  归纳为三盏灯)           │
│  PreToolUse/PostToolUse/ │                    │                          │
│  SessionEnd)             │                    │                          │
└─────────────────────────┘                    └──────────────────────────┘
Claude Code (原生 Windows)                      Windows(同一台机器)
┌─────────────────────────┐                    ┌──────────────────────────┐
│ adapters/claude/hook.ps1 │  写入 JSON 文件    │ windows/beacon-widget/   │
│ (相同的 8 个事件)        │ ─────────────────► │ beacon-widget.exe        │
│                          │  每个 sid 一个文件 │ (同一个文件,同一个      │
└─────────────────────────┘                    │  目录)                   │
        │                                       └──────────────────────────┘
        └─ 同时触发一条 Windows toast 通知(由配置项 "toast" 控制是否触发)
```

- **`adapters/claude/hook.sh`**——WSL 端的 hook。绑定到 Claude Code 的
  `UserPromptSubmit`、`Notification`、`Stop`、`SubagentStart`、
  `SubagentStop`、`PreToolUse`、`PostToolUse`、`SessionEnd` 这几个 hook
  事件(`PreToolUse`/`PostToolUse` 是 v2 收尾 Pass B 新增的保活
  keep-alive,见下文"hook 消费的事件"表格里的 `touch`;`SessionEnd` 是
  "已关闭会话仍然亮灯"僵尸问题的修复,见下文的 `session_end`)。每次事件
  触发时,它都会对该会话的状态文件执行"读取-合并-写入"(`SessionEnd`
  则是删除),然后可选地通过 `powershell.exe` 互操作触发一条 Windows
  toast 通知。
- **`adapters/claude/hook.ps1`**——原生 Windows 端的 hook。同样的八个事件、同样
  的读取-合并-写入逻辑、同样的 toast 触发条件——只是直接跑在 PowerShell 里,
  不需要经过 WSL/互操作这一步,因为 Claude Code 和 toast 相关 API 本来就在
  同一台机器上。具体如何与 `hook.sh` 保持行为一致,详见下文"两个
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

hook(WSL 用 `adapters/claude/hook.sh`,原生 Windows 用 `adapters/claude/hook.ps1`——
见下文"两个 hook 变体的对等关系")绑定了八个 Claude Code hook 事件:

| 事件 | hook 读取的字段 | 用途 |
|-------|------------------------|----------|
| `UserPromptSubmit` | `hook_event_name`、`session_id`、`cwd`、`agent_type`、`prompt` | 开启一个回合:`main_turn = working`,`state = working`,`reason` 清空,`task` 取自 `prompt` 的前约 40 个字符 |
| `Notification` | `hook_event_name`、`session_id`、`cwd`、`agent_type`、`message` | 若子任务仍活跃则 `state = working`,否则为 `waiting`(需要你)——与 `Stop` 的计数判断逻辑一致。写入 `waiting` 时同时设置 `reason`——若是真正的回合中途请求(`main_turn == working`)则为 `"permission"`,否则(回合已结束后的空闲提醒)为 `"phase_done"` |
| `Stop` | `hook_event_name`、`session_id`、`cwd`、`agent_type`、`last_assistant_message` | 结束一个回合:`main_turn = ended`;若子任务仍活跃则 `state = working`,否则为 `waiting` 并附带 `reason = "phase_done"`。`msg` 取自 `last_assistant_message` 约 110 字符的片段 |
| `SubagentStart` | `hook_event_name`、`session_id`、`agent_id` | 把 `agent_id` 加入该主会话的活跃子任务集合;`state = working`,`reason` 清空 |
| `SubagentStop` | `hook_event_name`、`session_id`、`agent_id`、`exit_reason` | 把 `agent_id` 从活跃子任务集合中移除;若这次移除让集合归零且主回合已结束,则 `state = bg_done`,否则为 `working`——无论哪种,`reason` 都会被清空 |
| `PreToolUse` | `hook_event_name`、`session_id` | **保活(keep-alive,v2 收尾 Pass B)**:共享引擎的 `touch` 操作——只重新盖 `ts` 戳,`state`、`reason` 及其他字段原样不动。若该 sid 尚无记录文件(理论上不该发生,`turn_start` 应该已经先写过),静默跳过 |
| `PostToolUse` | `hook_event_name`、`session_id` | 与 `PreToolUse` 相同的 `touch` 操作——两者都绑定,让 `ts` 在每次工具调用前后都刷新一次 |
| `SessionEnd` | `hook_event_name`、`session_id` | **已关闭会话的僵尸问题修复**:共享引擎的 `session_end` 操作——删除该会话的 sid 文件(以及它的内部记录文件,见下文"hook 内部记录"),让一个已关闭的会话不再点亮任何一盏灯。当 Claude Code 会话关闭/退出时触发(正常结束、终端被关闭,或进程被杀死)。若 sid 文件已经不存在则静默跳过。从不弹 toast |

`session_id` 始终是**主**会话的 id,即便在 `SubagentStart`/`SubagentStop`
事件里也是如此——hook 正是靠这个来给自己的内部每会话记录建立索引(详见
[`lamp-semantics.md`](lamp-semantics.md)的状态机)。`SubagentStart`/
`SubagentStop` 载荷里的 `agent_type`/`cwd` 描述的是*子任务*本身,而不是父
会话,所以 hook 刻意不会用它们去覆盖 sid 文件的 `who`/`cwd` 字段(见
`hook.sh` 的 `write_sid()` 中的 `identity=False`)。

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

`UserPromptSubmit`、`SubagentStart`、`SubagentStop`、`PreToolUse`、
`PostToolUse`、`SessionEnd` 无论如何都不会弹 toast——一个后台完成的
toast 提醒是一个合理的未来增强方向,目前尚未实现。

环境变量 `BEACON_TOAST`(`red`/`all`/`off`)会覆盖配置文件中的设置,便于
快速手动测试(见 [`install.md`](install.md)"手动测试"一节)。

hook 与挂件的加载器一样,容忍 `config.json` 中的 `//` 注释和尾随逗号(见
[`config.md`](config.md)),因此一份全新、未经改动、带完整注释的首次运行
文件会被立即正确识别——不必等到挂件自身的读-改-写流程先把注释剥离掉之后
才生效。

## 每会话 sid 文件(契约本身)

每个会话对应一个 JSON 文件,以 Claude Code 的 `session_id` 命名。

### sid 文件写入位置(`BEACON_TRANSPORT`)

**v2 Phase 1 默认(已实现,`v2-phase1` 分支)**:`adapters/claude/hook.sh`(WSL)
写入**本机本地**目录——`$BEACON_LOCAL_SESSIONS_DIR`,默认
`$HOME/.beacon/sessions`——不再跨文件系统写到 Windows 挂载点,这样
[`beacon-serve`](serve.md)(跑在同一台主机上)可以直接读取它。

设置 `BEACON_TRANSPORT=windows-mount` 可以恢复完整的 v1 行为(见下表)——
作为一个仍然受支持的兜底路径,不依赖 `beacon-serve`/挂件的 HTTP `sources`
就能继续工作:

```
Windows 路径: C:\Users\<user>\.beacon\sessions\<sid>.json
从 WSL 访问:  /mnt/c/Users/<user>/.beacon/sessions/<sid>.json
```

Windows 用户名会在 hook 运行时动态解析(先用
`cmd.exe /c "echo %USERPROFILE%"`,失败则回退到
`powershell.exe -Command '$env:USERPROFILE'`,再不行用 `wslpath -u`)——
没有任何硬编码,解析结果会按运行缓存到
`${TMPDIR:-/tmp}/claude-beacon/winprofile.cache`,避免每次 hook 调用都要
新起一个 Windows 进程(不论 `BEACON_TRANSPORT` 取值如何,这个缓存的 Windows
profile 路径始终用于定位挂件的 `config.json`,即下文"toast 通知"读取的
`toast` 级别——这一点与 `BEACON_TRANSPORT` 无关)。

原生 Windows 的 hook(`hook.ps1`)一直就是写本机本地目录(它和挂件
本来就在同一台机器上,从未跨过文件系统),所以没有对应的 transport 开关。

### 契约本身

```json
{
  "sid": "<session_id>",
  "source": "claude",
  "host": "pc-wsl",
  "who": "nikita #a1b2",
  "task": "traffic-light widget",
  "state": "working|waiting|bg_done",
  "reason": "permission|phase_done|",
  "ts": 1737000000,
  "cwd": "/home/dev/projects/myrepo",
  "msg": "optional last-assistant snippet",
  "pid": 12345,
  "pid_start": "11311697"
}
```

`pid`/`pid_start`是可选字段,**只有 Linux/WSL 生产者会写**(详见下文字段
参考)——Windows 一侧的记录,或者 `hook.sh` 没能解析出 owning `claude`
进程时,会完全省略这两个字段。

| 字段 | 含义 |
|-------|------|
| `sid` | Claude Code 的 `session_id`——同时也是文件名(去掉 `.json`) |
| `source` | **v2 新增(已实现)。** 产生这条记录的 agent 工具,默认 `"claude"`,可用 `BEACON_SOURCE` 环境变量覆盖。每次 `write_sid()`/`Write-BeaconSidFile` 调用都会写入,与 `identity` 参数无关(它是主机级别的不变量,不是会话"身份"字段)。缺失时挂件按 `"claude"` 默认(见 [`architecture-v2.md`](architecture-v2.md)"v1 → v2 的兼容性") |
| `host` | **v2 新增(已实现)。** 产生这条记录的机器名(`hostname`/`$env:COMPUTERNAME`,解析失败则 `"unknown"`)。同样每次写入都会带上。缺失时挂件按本机主机名(本地目录消费者)或 `"localhost"`(HTTP 消费者,见 [`serve.md`](serve.md))默认 |
| `who` | 如果 hook 载荷里有 `agent_type` 就用它,否则用仓库目录名(`cwd` 的最后一段路径);末尾会附加一个 `#<sid 最后 4 位>` 的区分符,让两个同名 agent 的会话依然能区分开来。**`UserPromptSubmit` 是权威事件**——它总会(重新)写入 `who`。`Notification`/`Stop` 只在 `who` 缺失时才填充(绝不覆盖),因此一个字段不全的 `Notification`/`Stop` 载荷(缺 `agent_type`/`cwd`)永远不会把 `UserPromptSubmit` 建立的身份冲成 basename/`claude` 回退值——但如果某会话收到的第一个事件就是 `Notification`/`Stop`(adapter 半途接入),它仍会尽力种下 `who`。`SubagentStart`/`SubagentStop`/`PreToolUse`/`PostToolUse` 则完全不碰它 |
| `task` | 最近一次用户提示词的前约 40 个字符(只有 `UserPromptSubmit` 携带 `prompt`;其他每个事件都保留文件里原有的 `task`) |
| `state` | `working` / `waiting` / `bg_done` 三者之一——完整转换表见 [`lamp-semantics.md`](lamp-semantics.md)。`PreToolUse`/`PostToolUse`(`touch`)只重新盖 `ts` 戳,绝不改变这个字段 |
| `reason` | **adapter 侧新增字段。** 只用来限定 `waiting` 这一种记录——当红灯来自一次真正的回合中途 `Notification`(`main_turn == working`,无论子任务计数如何,此刻都必须挡在用户面前)时为 `"permission"`;当红灯来自没有子任务在跑的 `Stop`,或回合已结束之后才触发的空闲 `Notification` 时为 `"phase_done"`。任何非 `waiting` 的写入(`working`/`bg_done`)都会把它清空为 `""`——它绝不会从上一条 `waiting` 记录里延续下来。`touch` 不会碰它,和它不拥有的其他字段一样。两个 hook 变体写入的逻辑完全一致。目前挂件尚未消费这个字段(`LampReducer` 仍然只读 `state`)——用它做一个悬停标签/视觉区分是一个已记录的后续工作,不在引入这个字段的 adapter 侧改动范围内 |
| `ts` | 最后一次写入的 Unix 秒数——挂件用它来判断年龄/是否过期。对 `working` 会话用 `working_max_minutes`;对 `waiting`/`bg_done` 用 `stale_minutes`/`drop_minutes`(见 [`config.md`](config.md)、[`lamp-semantics.md`](lamp-semantics.md)"状态感知的过期")。`PreToolUse`/`PostToolUse` 会在每次工具调用前后重新盖这个戳,而不改变其他任何字段 |
| `cwd` | 主会话的工作目录,取自 hook 载荷。与 `who` 遵循同样的"权威 vs 填充"规则:`UserPromptSubmit` 总会(重新)写入;`Notification`/`Stop` 只在缺失时填充;subagent/tool 事件从不碰它 |
| `msg` | 可选。在 `Stop` 时填入 `last_assistant_message` 约 110 字符的片段。其他每个事件都不会改动它,因此它始终反映最近一个已完成回合的内容 |
| `pid` | **wrap-up 新增字段,只有 Linux/WSL 生产者会写。** 拥有这个会话的 `claude` 进程 pid,由 `hook.sh` 从自身向上遍历 `/proc` 祖先链,找到最近一个 `/proc/<pid>/comm` 为 `claude` 的祖先解析得到(见 `hook.sh` 里的"pid liveness"注释)。凡是本次事件的 envelope 携带了这个字段,`write_sid()` 就会写入记录——与 `source`/`host` 同样的"每进程不变量"处理方式,但是**只增不减**:如果某次事件的 envelope 没带 pid(这次没能解析出来),引擎会保留文件里已有的 `pid` 不动,而不是把它清空。Windows/`hook.ps1` 写的记录,或者 Linux 上祖先链解析失败的那次事件,都会完全省略这个字段(不会写成 `null`)——见 `hook.ps1` 自己的对等关系说明注释。这个字段由 `serve/beacon_serve.py` 的 pid 存活性回收器消费(见 [`serve.md`](serve.md)),用来把一条 owning 进程已经死亡/被挂起的 `working` 记录过滤掉;挂件本身不读取这个字段 |
| `pid_start` | **wrap-up 新增字段,只有 Linux/WSL 生产者会写。** `pid` 的启动时间(field 22,clock ticks,取自 `hook.sh` 解析那一刻的 `/proc/<pid>/stat`),以字符串形式存储——这是一个"pid 被复用"防护:如果后续某次存活性检查发现该 pid 上确实有一个活着的进程,但启动时间*不一样*,说明那是一个凑巧分到同一个 pid 的、完全不同的进程,回收器会把原来的会话判定为已死亡。写入/省略规则与 `pid` 完全一致(adapter 能解析出来时才有;某次事件的 envelope 没带就保留原值;adapter 压根解析不出 pid 时则从不写入) |

hook 通过"先写临时文件,再 rename"(在同一文件系统上是原子操作)的方式写
每个文件,因此挂件轮询时永远不会读到一个写了一半的文件——即便读到一个
格式错误的文件,也只会被当作"这一轮跳过,下一轮再试",绝不会导致崩溃。
挂件从不写这些文件,只读取它们(`SessionRecord.cs`/`SessionStore.cs`)。

### `SessionEnd`——删除 sid 文件(会话关闭语义)

与上面所有事件不同,`SessionEnd` 从不写入 sid 文件——它会**删除**该文件
(以及这个会话在 `${TMPDIR:-/tmp}/claude-beacon/agents/<sid>.json` 下的
内部记录文件,bash 一侧还有对应的 `.lock` 文件——见下文"hook 内部记录")。
这是"已关闭会话仍然亮灯"僵尸问题的修复:此前,关闭/退出一个 Claude Code
会话根本不会触发任何 beacon hook,所以一个回合中途被杀死的会话会一直停在
`working`(绿灯)直到 `working_max_minutes`(默认 12 小时)才过期,而一个
已关闭的 `waiting`/`bg_done` 会话则会一直挂着,直到被挂件自身的过期/丢弃
判定处理掉。`SessionEnd` 直接在源头堵上了这个缺口:会话一关闭,它的 sid
文件立刻就没了,挂件下一次轮询就不会再把它算进任何一盏灯。尽力而为、
静默处理:sid 文件/内部记录文件已经不存在(本来就已经没了,或者从来
没写过)时是空操作,不是错误——与其他每个事件相同的绝不抛错契约。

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
计数时发生竞态丢失。`SessionEnd` 会删除这个文件以及它的 `.lock` 文件
(尽力而为,若已经不存在则静默跳过)——见上文"`SessionEnd`——删除 sid
文件"。

两个 hook 变体还会把每个事件的原始载荷追加写入一份共享日志:
`${TMPDIR:-/tmp}/claude-beacon/debug.log`(WSL)/
`%TEMP%\claude-beacon\debug.log`(原生 Windows)——无论 sid 文件写入或 toast
是否成功,每个载荷都会记一行。

## 两个 hook 变体的对等关系

`adapters/claude/hook.sh`(WSL)和 `adapters/claude/hook.ps1`(原生 Windows)都完整
实现了上面的全部事件集合和状态机——同样的 8 个事件、同样的
`working`/`waiting`/`bg_done` 三态外加 `reason` 限定符、同样的转换表、同样的
`main_turn` + 活跃子任务计数记录、同样的"`SessionEnd` 删除 sid 文件"语义、
同样的绝不抛错保证。以下是两者在实现机制上(而非行为上)
必然不同的几处说明:

| 关注点 | `hook.sh`(bash) | `hook.ps1`(PowerShell) |
|---------|-------------------------|----------------------------------|
| 读取 hook 载荷 | 从标准输入 | `[Console]::In.ReadToEnd()` |
| 解析 `C:\Users\<user>\...` | 依次尝试 `cmd.exe`/`powershell.exe`/`wslpath`,缓存到 `${TMPDIR}/claude-beacon/winprofile.cache` | 直接使用 `$env:USERPROFILE`——不需要跨系统解析,本来就已经在 Windows 上 |
| sid 文件写入位置 | `/mnt/c/Users/<user>/.beacon/sessions/<sid>.json` | `%USERPROFILE%\.beacon\sessions\<sid>.json`——与挂件轮询的是同一个文件、同一个目录 |
| `who` 判别逻辑 | `agent_type` 或仓库目录名 + `#<sid 最后 4 位>` | 逻辑完全相同,同样的载荷会得到逐字节相同的结果 |
| `SessionEnd` 的删除方式 | Python 引擎里的 `os.remove()`,作用于 sid 文件 + `agents/<sid>.json` + `agents/<sid>.lock` | `Remove-Item -Force -ErrorAction SilentlyContinue`,作用于 sid 文件 + `agents/<sid>.json`(没有单独的锁文件——PowerShell 一侧用的是命名 `Mutex`,不是锁文件,所以没有额外要删的东西) |
| 每会话内部记录(`main_turn` + 活跃子任务集合) | `${TMPDIR}/claude-beacon/agents/<sid>.json` 下的 JSON 文件 | 相同的结构,相同的位置,只是在 `$env:TEMP\claude-beacon\agents\<sid>.json` 下 |
| 对该记录文件的跨进程锁 | 对 `agents/<sid>.lock` 使用 `flock` | 一个命名的、跨进程的 `System.Threading.Mutex`(`Global\BeaconAgentState_<sid>`)——原生 Windows 上等价的排它锁保证 |
| sid 文件的原子写入 | 临时文件 + `os.replace` | 临时文件 + `Move-Item -Force`——同样的"同一文件系统内 rename"保证 |
| Toast | 通过 shell 调用 `powershell.exe` 执行 WinRT toast 代码块 | 同样的 WinRT toast XML,进程内直接调用(不需要 shell 调用)——同样的 `toast` 配置判断,同样的 `BEACON_TOAST` 环境变量覆盖 |
| 调试日志 | `${TMPDIR:-/tmp}/claude-beacon/debug.log` | `$env:TEMP\claude-beacon\debug.log`——同样的"每行一个原始载荷"格式 |

`adapters/claude/hook.ps1` 通过 `windows/install-hook.ps1`(见
[`install.md`](install.md))绑定,而不是 `adapters/claude/install.sh`——后者
面向的是 WSL 的 `settings.json`,前者面向的才是 Windows 自身的。
</content>
