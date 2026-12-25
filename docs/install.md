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
| **WSL** | WSL(Linux) | `adapters/claude/hook.sh`(bash) | WSL 的 `~/.claude/settings.json` | WSL 内的 `~/.beacon/sessions/`;设 `BEACON_TRANSPORT=windows-mount` 时为 `/mnt/c/Users/<user>/.beacon/sessions/` |
| **原生 Windows** | 直接在 Windows 上,不经过 WSL | `adapters/claude/hook.ps1`(PowerShell) | Windows 自己的 `%USERPROFILE%\.claude\settings.json` | 本机的 `%USERPROFILE%\.beacon\sessions\` |

两种 hook 变体写同样格式的每会话 JSON,处理同样的 8 个事件(`UserPromptSubmit` /
`Notification` / `Stop` / `SubagentStart` / `SubagentStop` / `PreToolUse` /
`PostToolUse` / `SessionEnd`),但 `hook.ps1` 用的是较早的规则:没有 `idle` 状态、
不支持跳转、`reason` 取值较少。见 [`event-schema.md`](event-schema.md)"两个 hook 变体的
对等关系"。挂件(`windows/beacon-widget/`)并不关心、也不需要知道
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
- **仅 WSL 拓扑**:WSL 里需要能访问到 `python3`(`adapters/claude/hook.sh`、
  共享的 `adapters/_lib/beacon_adapter_engine.py`,以及
  `adapters/claude/install.sh`/`uninstall.sh` 都用它来处理 JSON),并且需要
  能从 WSL 访问到 `cmd.exe`/`powershell.exe`(标准的 WSL↔Windows 互操作,
  默认开启)。
- **仅原生 Windows 拓扑**:除了上面 Windows 一侧的前置条件外不需要别的——
  `adapters/claude/hook.ps1` 和 `windows/install-hook.ps1` 都是纯 PowerShell,
  不需要额外的解释器。

## 快速开始(file 模式——默认)

最简单、也是大多数人想要的部署:Claude Code 和挂件在**同一台 Windows 机器**
上,不需要从另一台机器查看,**完全不跑 `beacon-serve`**。三步:

1. **构建挂件**(一次,在 Docker 里——本机不需要装 .NET):
   ```bash
   cd /path/to/beacon && ./build-widget.sh
   ```
2. **把 hook 接入 Claude Code 的 settings.json**——按 Claude Code 跑在哪里选:
   - **原生 Windows**:绑定 `hook.ps1`(粘贴下文"路径 B"的代码块,或跑
     `windows/install-hook.ps1`)。直接写 `%USERPROFILE%\.beacon\sessions`。
   - **WSL**:绑定 `hook.sh`,并在命令前加上 `BEACON_TRANSPORT=windows-mount`
     (见下文"路径 A"和 [`event-schema.md`](event-schema.md)"sid 文件写入
     位置"),让它跨文件系统写到挂件读取的那个 Windows sessions 目录。
3. **运行挂件**,`config.json` 里 `sources` 保持默认的空列表:
   ```powershell
   & "C:\path\to\beacon\windows\beacon-widget\publish\beacon-widget.exe"
   ```
   保持 `"sources": []`——这**就是** file 模式(挂件直接读本地 sessions 目录,
   见下文 [`config.md`](config.md)"`sources`")。

就这些——没有 `beacon-serve`、没有 HTTP、没有 token。如果你想从**另一台
机器**查看会话,那需要的是 serve 模式——见下文"生产者安装——进阶:多主机 /
远程查看"和 [`deploy-runbook.md`](deploy-runbook.md)。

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
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "Notification": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "Stop": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "SubagentStart": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "SubagentStop": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "PreToolUse": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "PostToolUse": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "SessionEnd": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ]
  }
}
```

`PreToolUse`/`PostToolUse` 是 v2 收尾 Pass B 新增的保活(keep-alive)绑定——
刷新 `ts`,并识别提问和已得到回应的提示,不产生任何 toast,见 [`event-schema.md`](event-schema.md)
"hook 消费的事件"。`SessionEnd` 是已关闭会话的僵尸问题修复——会删除该
会话的 sid 文件,让一个已关闭的会话不再继续亮灯;同样从不产生 toast。
(把路径换成你克隆本仓库后 `adapters/claude/hook.sh` 的绝对路径。)重启/重新
加载你的 Claude Code 会话以生效。

如果你已经有另一个绑定在这些事件上的、会触发通知/toast 的 hook,请在
确认 Beacon 正常工作之后移除那条绑定——否则你会同时收到两份 toast。

**……或者使用安装脚本(可选):**

```bash
# 建议先审查一遍脚本内容,然后执行:
bash /path/to/beacon/adapters/claude/install.sh --dev
```

`--dev` 是这里推荐的快速本地验证方式——直接绑定**这个仓库自己**的
`adapters/claude/hook.sh` 路径(而不是先安装到 `$BEACON_HOME` 再绑定,见下文
"生产者安装")。如果 `~/.claude` 不存在会先创建它(以及一个空的
`settings.json`),会先备份任何已存在的 `~/.claude/settings.json`(在旁边
生成一份带时间戳的 `.beacon-backup-<ts>` 副本),然后**合并**一条新的 hook
绑定,把 `adapters/claude/hook.sh`(绝对路径)绑定到全部 8 个事件上(含 v2 收尾 Pass B 新增的 PreToolUse/PostToolUse 保活事件,以及 SessionEnd 已关闭会话僵尸问题修复,见 event-schema.md),做法
与手动粘贴完全一致。它**不会**清空这些事件上已有的内容:任何已经绑定在
那里的其他 hook 都会被完整保留,`settings.json` 里的其他每个键也是如此。
它是幂等的——重复运行会通过脚本路径识别出 Beacon 自己的绑定并跳过,不会
堆叠出重复条目。如果在任意一个事件上检测到已有的非 Beacon 绑定,脚本会
打印警告,并且**不会**去改动它。

**卸载(WSL 主机,如果你用的是安装脚本):**

```bash
bash /path/to/beacon/adapters/claude/uninstall.sh --dev
```

先备份 `settings.json`,然后*只*移除这 8 个事件里属于 Beacon 的命令条目
(其他内容——任何其他 hook、其他键——都保持不变),并且作为附带操作,尽力
移除 Windows 登录启动快捷方式(通过 `powershell.exe` 互操作——如果互操作
不可达,也绝不会让脚本失败)。可逆:重新运行
`adapters/claude/install.sh --dev`(以及 `windows/install.ps1`)即可恢复。
(如果你是手动设置的 hook,自己删掉那段配置即可。)

**挂件端(Windows)**——与路径 B 的挂件步骤相同,见下文。

### 生产者安装——进阶:多主机 / 远程查看(serve 模式,稳定安装目录)

> **这是进阶的 serve 模式路径,单机用户用不到。** 只有当你想从**另一台
> 机器**查看会话(挂件跑在与 Claude Code 不同的主机上)时才需要它——它会
> 装上 `beacon-serve`(把本机 sessions 目录通过 HTTP 暴露出去),挂件那边的
> `sources` 再填 `{url, token}`。如果你只是单机使用,用上面的"快速开始
> (file 模式)"即可,跳过本节。完整的两种模式部署顺序见
> [`deploy-runbook.md`](deploy-runbook.md)。

> **v2 Phase 1/Phase 2 均已实现(`v2-wrapup` 分支,尚未合并/上线)。** 见下文
> 第 3 步——`beacon-serve` 的 systemd 单元默认绑定 `0.0.0.0`(而非仅回环),
> token 是唯一的安全边界。**2026-07 wrap-up**:安装脚本按"生产者跟随 agent
> 走"这条原则拆成了两个独立的部分——`beacon-serve` 本身(一台主机装一次,
> 与工具无关)和每个 agent 工具各自的 adapter(每个工具装一次)——见下文。
> 完整的、从零到自检的部署顺序见 [`deploy-runbook.md`](deploy-runbook.md)。

上文的手动粘贴和 `adapters/claude/install.sh --dev` 都是把 hook 绑定到
**这个 git 仓库自己**的 `adapters/claude/hook.sh` 路径上——对一次性验证
足够,但如果你打算让 hook 长期挂着、尤其是同时跑
[`beacon-serve`](serve.md),这意味着源码 == 运行时:一次
`git pull`/`checkout`/切换 worktree 会直接改动一个正在被绑定/运行中的服务
所依赖的文件。以下两个脚本把生产者栈从仓库复制到一个稳定的安装目录,然后
把绑定都指向**那份安装好的拷贝**,而不是仓库本身——仓库之后只是源码,不再
是运行时:

- **`install/install-serve.sh`**——只装 `beacon-serve`(与工具无关,一台
  主机一次)。
- **`install/install-adapter.sh <tool>`**——装某一个 agent 工具的
  adapter(每个工具一次;Claude Code 是 `install-adapter.sh claude`)。

`install/install-producer.sh` 仍然存在,作为这两步的**薄封装**(等价于
先跑 `install-serve.sh` 再跑 `install-adapter.sh claude`——Evan 实际用的
单机 WSL 场景),不重复任何逻辑,所以任何引用它的地方都不会失效。

**`$BEACON_HOME` 目录布局**(默认 `~/.beacon`,可通过同名环境变量覆盖——
这也是让整套机制可以针对一个草稿前缀做测试的原因):

| 路径 | 内容 |
|------|------|
| `$BEACON_HOME/bin/` | `beacon_serve.py`、`run-beacon-serve.sh`(装 `beacon-serve`)|
| `$BEACON_HOME/bin/adapters/_lib/` | 共享的、对工具无感知的核心(`beacon-adapter.sh`/`.ps1`、`beacon_adapter_engine.py`)——装任意一个 adapter 时都会被拷贝/刷新一次 |
| `$BEACON_HOME/bin/adapters/<tool>/` | 某个工具的 adapter 运行时文件(例如 `adapters/claude/` 下的 `hook.sh`/`hook.ps1`)——安装出来的布局**原样镜像**仓库自己的 `adapters/` 目录结构,所以 `hook.sh` 里"往上一级找 `_lib`"这类相对路径假设,装完之后完全不需要重写就能继续成立 |
| `$BEACON_HOME/sessions/` | 每会话 JSON 文件(某个 adapter 写入,`beacon-serve` 读取) |
| `$BEACON_HOME/token` | `beacon-serve` 的 bearer token(chmod 600)——只在不存在时生成一次,重复安装不会让你已经填进挂件 `sources` 配置的 token 失效。这是 token 的**唯一权威来源**——`beacon_serve.py` 通过 `--token-file` 直接读取这个文件,不存在派生的 env 文件 |

**安装 `beacon-serve`(每台生产者主机一次):**

```bash
bash /path/to/beacon/install/install-serve.sh
```

做的事情(完整细节见脚本内注释):

1. 把 `serve/beacon_serve.py` 拷贝进 `$BEACON_HOME/bin/`(`chmod +x`),重新生成一份 `run-beacon-serve.sh`。
2. `$BEACON_HOME/token` 不存在时生成一个随机 token(`chmod 600`)——已存在则原样保留。
3. 写入/覆盖 systemd 用户单元 `~/.config/systemd/user/beacon-serve.service`——`ExecStart` 直接带上 `--sessions-dir $SESSIONS_DIR --token-file $TOKEN_FILE --host $BEACON_SERVE_HOST` 参数运行安装好的 `beacon_serve.py`(`$BEACON_SERVE_HOST` 默认是 `0.0.0.0`——每一张网卡,不再仅回环——这样已安装的服务才能通过 LAN 或你自己搭的任何 VPN(例如 Tailscale)访问到;此时 bearer token 是唯一的访问控制边界,安全提示见 [`serve.md`](serve.md)"绑定"一节。安装时可以覆盖,例如 `BEACON_SERVE_HOST=127.0.0.1 bash install/install-serve.sh`,让某一次安装继续保持仅回环),token 由 `beacon_serve.py` 自己在启动时从 `$BEACON_HOME/token` 读取,不再有派生的 `EnvironmentFile`。**这一步只写文件**——不会自动跑 `systemctl --user daemon-reload`/`enable`/`start`(见下文"上线")。

**安装一个 adapter(每个这台主机要跑的 agent 工具各一次):**

```bash
bash /path/to/beacon/install/install-adapter.sh claude
```

做的事情(完整细节见脚本内注释):

1. 校验 `adapters/claude/install.sh` 在这个仓库里存在(`<tool>` 缺失或未知会打印用法 + 当前仓库里可用的工具列表,非零退出)。
2. 把共享的 `adapters/_lib/*` 拷贝/刷新进 `$BEACON_HOME/bin/adapters/_lib/`。
3. 把 `adapters/claude/hook.*`(`hook.sh`、`hook.py`、`hook.ps1`)和 `translate.py` 拷贝进 `$BEACON_HOME/bin/adapters/claude/`。
4. 跑 `adapters/claude/install.sh`(带上 `$BEACON_INSTALLED_ADAPTER_DIR` 指向刚装好的目录)——把 hook 绑定重新指向安装路径,绑定全部 8 个事件:与手动粘贴/`--dev` 同样的合并/备份/幂等保证(不清空事件、不动其他 hook、备份 settings.json、对已有非 Beacon 绑定只警告不改动),外加一条:如果检测到**这个仓库自己**旧的 hook 绑定、pre-v2 的 `hook/beacon-hook.sh` 路径,或更早一次安装留下的绑定,会把它**替换**成新的安装路径绑定,而不是让两者同时存在、造成重复写入/重复 toast。

**本机有 `beacon-serve` 时更快的方式:HTTP hook。**

```bash
bash /path/to/beacon/install/install-adapter.sh claude --http
```

它把同样的 8 个事件绑定成 Claude Code 的 `type: "http"` hook,发给 `beacon-serve`
的本机 ingest listener,替换掉 command 绑定。每个事件不再启动进程(实测每个事件不到
1 ms,command hook 约 18 ms),写出的记录相同。代价:`beacon-serve` 必须在本机运行。
它不在线时灯不更新,而且 Claude Code 在每个事件上等 2 秒。不带 `--http` 再跑一次即可
换回;每次运行都会替换掉另一种绑定。见 [`serve.md`](serve.md)"Ingest"。

如果这台主机还跑另一个 agent 工具,对那个工具再跑一次
`install-adapter.sh <tool>` 即可,互不影响。

**上线——需要 Evan 明确批准的独立步骤,以上两个安装脚本只打印、不会替你执行:**

```bash
systemctl --user daemon-reload
systemctl --user enable --now beacon-serve
loginctl enable-linger "$USER"   # 让 beacon-serve 在你登出后依然继续跑
```

（systemd 用户实例默认只在有活跃登录会话时运行;`enable-linger` 解除这个限制。）

**token 协调:** 挂件 `sources` 配置里,这个生产者对应条目的 `token` 必须
与 `$BEACON_HOME/token` 里的值完全一致——见 [`serve.md`](serve.md)"挂件侧
怎么接"。

**卸载:**

```bash
bash /path/to/beacon/install/uninstall-adapter.sh claude     # 先解绑某个工具
bash /path/to/beacon/install/uninstall-serve.sh              # 再拆 beacon-serve;保留 sessions/ 和 token
bash /path/to/beacon/install/uninstall-serve.sh --purge      # 连 sessions/ 和 token 一起删除
```

`uninstall-adapter.sh <tool>` 反向操作 `install-adapter.sh <tool>`:跑
`adapters/<tool>/uninstall.sh` 解绑(备份 settings.json),然后删除
`$BEACON_HOME/bin/adapters/<tool>/` 下的拷贝(刻意保留 `adapters/_lib/`——
其他 adapter 可能还依赖它,而且它只是几 KB 的只读库代码,留着无害)。
`uninstall-serve.sh` 停止+禁用 systemd 服务、删除 unit 文件、移除
`$BEACON_HOME/bin/` 下 `beacon-serve` 的运行时拷贝。默认保留 `sessions/`
数据和 `token`(挂件配置可能已经引用它);`--purge` 连它们一起删除,
`$BEACON_HOME` 本身如果因此变空也会被删掉。

`install/install-producer.sh`/`uninstall-producer.sh` 仍然可用,作为上面
两步的薄封装(常见单机 WSL 场景):

```bash
bash /path/to/beacon/install/install-producer.sh
bash /path/to/beacon/install/uninstall-producer.sh          # 保留 sessions/ 和 token
bash /path/to/beacon/install/uninstall-producer.sh --purge  # 连 sessions/ 和 token 一起删除
```

**草稿前缀测试(不碰真实安装):** 所有安装/卸载脚本都支持 `BEACON_HOME`、
`CLAUDE_SETTINGS_FILE`(与上文安装脚本的既有约定一致)、
`SYSTEMD_USER_UNIT_DIR` 三个环境变量覆盖,指向草稿路径即可在不影响真实
安装、不触碰真实 systemd 用户服务的前提下验证合并/幂等/清理行为。
`install-serve.sh`/`install-producer.sh` 还支持 `BEACON_SERVE_HOST`(仅
安装时生效,直接烘焙进生成的 unit 文件的 `ExecStart` 里);这个变量与
草稿/真实无关,因为它调的是绑定地址,不是路径。生成的 unit 文件可以用
`systemd-analyze --user verify <unit文件路径>` 静态校验,不需要把它接入
真正的 systemd 用户实例。

**`adapters/claude/install.sh --dev`/`uninstall.sh --dev` 仍然可用**,作为
快速本地验证/开发迭代的便捷方式(直接绑定仓库路径,不经过
`install-adapter.sh` 的拷贝步骤)——这是 pre-v2 的 `hook/install.sh`/
`hook/uninstall.sh` 那条"开发迭代快速绑定"能力的直接延续,现在覆盖全部 8
个事件(旧脚本当年只绑定 3 个,预留在 `SubagentStart`/`SubagentStop` 加入
之前,一直没有跟着更新——这次顺手补上,不再是一个安静的缺口;`PreToolUse`/
`PostToolUse` 是这次 v2 收尾 Pass B 新增的保活事件;`SessionEnd` 是已关闭
会话的僵尸问题修复)。但如上文
所述,如果你打算让它长期挂着,`install-serve.sh` + `install-adapter.sh`
才是推荐路径,原因就是开头那段"源码 == 运行时"的风险。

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
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ],
    "Notification": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ],
    "Stop": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ],
    "SubagentStart": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ],
    "SubagentStop": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ],
    "PreToolUse": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ],
    "PostToolUse": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ],
    "SessionEnd": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ]
  }
}
```

`PreToolUse`/`PostToolUse` 是 v2 wrap-up Pass B 的 keep-alive 绑定——理由与
路径 A 上面完全相同的两项一致。`SessionEnd` 是已关闭会话的僵尸问题修复——
理由与路径 A 上面的那一项一致。(把路径换成你克隆本仓库的实际位置。)重启/
重新加载你的 Claude Code 会话以生效。与路径 A 一样,一旦确认 Beacon 正常
工作,就移除这些事件上任何旧的、会触发通知/toast 的 hook 绑定,以避免收到
两份 toast。

**……或者使用安装脚本(可选):**

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\path\to\beacon\windows\install-hook.ps1"
```

与上面的 `adapters/claude/install.sh --dev` 提供同样的合并/备份/幂等保证,
但目标是 Windows 自己的 `%USERPROFILE%\.claude\settings.json`,绑定的是
`adapters/claude/hook.ps1`(通过上面展示的同一条
`powershell.exe -NoProfile -ExecutionPolicy Bypass -File "...\hook.ps1"`
命令),覆盖同样的全部 8 个事件(**v2 wrap-up Pass C**:这个安装脚本以前只
绑定前 3 个——`UserPromptSubmit` / `Notification` / `Stop`——这让原生
Windows 的 Claude 安装缺少 `adapters/claude/install.sh` 早就覆盖了的
`PreToolUse`/`PostToolUse` keep-alive 修复;这里把它修好,让两条路径绑定的
事件集合和 `adapters/claude/hook.ps1` 自身处理的完全一致;`SessionEnd` 是
后来随已关闭会话僵尸问题修复一起加入的)。同样会检测并
警告已有的绑定,同样保证"绝不改动其他任何键"。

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

如果想让它随登录自动启动,有两种方式——见下文"挂件自装"这个更完整的
一步式选项,或者仅创建一个启动快捷方式(不拷贝 exe、不写 config.json 模板)
的更轻量方案:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\path\to\beacon\windows\install.ps1"
```

这会在你的启动文件夹里放一个快捷方式
(`%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Beacon.lnk`),
直接指向已构建好的 exe。重复运行安装脚本会覆盖同一个快捷方式,而不是
再叠加一个;如果你还没构建 exe,它会报出清晰的错误信息。卸载可以用
`windows\uninstall.ps1`(同时会清理 hook 绑定,如果有的话——见上文),
或者直接删掉那一个 `.lnk` 文件。

### 挂件自装——`beacon-widget.exe --install` / `--uninstall`

**v2 polish**——比上面的 `windows\install.ps1`(仅创建启动快捷方式,exe 得
自己先构建、自己放到某个位置)更完整的一步式替代方案:把已构建好的 exe
拷贝到一个稳定的每用户安装目录,写好首次运行的 config.json 模板,并同时
创建开始菜单快捷方式和(可选的)开机自启动快捷方式。**无需管理员权限**,
**不会**触碰防火墙或任何网络配置——纯粹是文件 + 快捷方式操作。可以在任意
位置运行(例如 `D:\beacon-widget.exe --install`),因为它拷贝的是"当前正在
运行的这个 exe 自己",而不是相对于某个固定路径去找。

```powershell
& "C:\path\to\beacon\windows\beacon-widget\publish\beacon-widget.exe" --install
# 不想开机自启动,加 --no-autostart:
& "...\beacon-widget.exe" --install --no-autostart
# 不想安装完立刻启动,加 --no-launch:
& "...\beacon-widget.exe" --install --no-launch
```

做的事情:

1. 把正在运行的这个 exe 拷贝到 `%USERPROFILE%\.beacon\bin\beacon-widget.exe`
   (自动创建目录)。如果已经是从这个安装路径运行的(例如重复执行
   `--install` 来更新一个已安装的拷贝),就跳过拷贝这一步,直接打印"已经是
   安装路径,exe 未变动"。**v2 wrap-up Pass C**:如果**之前**安装过的
   `beacon-widget.exe`(和当前运行 `--install` 的这个进程不是同一个)正从
   这个路径运行并锁住了这个文件,直接覆盖拷贝会因为 Windows 的共享冲突而
   失败——`--install` 现在会检测这种情况,找到那个正好从这个安装路径运行的
   实例(绝不会碰从别处运行的进程,例如一个开发构建),尽力停掉它(先尝试
   优雅关闭,约 2 秒内不行就强制结束),然后重试一次拷贝。绝不提权,也绝不
   触碰防火墙/网络——这里只是停掉当前用户自己已经拥有的一个进程。如果停掉
   之后仍然无法拷贝(停止尝试失败,或者别的什么东西还占着这个文件),会打印
   一条清晰的 `error: ... please close the running Beacon and retry
   --install.` 提示并以非零码退出,而不是悄悄失败——多亏了下文提到的同一套
   `AttachConsole` 反馈机制,这条提示在控制台里看得见。两种情况下都是幂等
   的:手动关掉 Beacon 之后再重新执行 `--install`,效果和以前完全一样。
2. 如果 `%USERPROFILE%\.beacon\config.json` 还不存在,写入完整的带注释
   JSONC 模板(与首次运行 GUI 时自动写入的模板一模一样,同一个源头
   `BeaconConfig.ConfigTemplateJson`——见 [`config.md`](config.md))——如果
   已经存在,**完全不touch它**(不会覆盖你已经填好的 token/sources)。
3. 尽力把内嵌的 `beacon.ico` 资源拷贝一份到安装目录里(纯粹方便查看,不
   影响下面两个快捷方式的图标——它们指向的是 exe 本身,exe 自带图标资源
   `ApplicationIcon`,无论这一步成功与否)。
4. 创建开始菜单快捷方式
   (`%APPDATA%\Microsoft\Windows\Start Menu\Programs\Beacon.lnk`),指向
   安装好的 exe。
5. 创建启动文件夹快捷方式(开机自启动,
   `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Beacon.lnk`)——
   除非传了 `--no-autostart`,这种情况下会跳过创建,并且如果之前已经有一个
   自启动快捷方式,会主动删除它(让这个开关在重复运行时依然有意义,不只是
   首次安装才生效)。
6. 安装成功后,会启动刚安装好的挂件(除非传了 `--no-launch`),这样就不用
   自己再去找到它、双击运行。如果看起来已经有一个实例在运行,会跳过启动
   (并打印一条说明);即使这个判断没起作用,多启动出来的第二个实例也会
   自己安静退出(挂件自带的单实例保护——见
   [`lamp-semantics.md`](lamp-semantics.md))。`--uninstall` 永远不会启动
   任何东西。

幂等——可以反复运行任意次数:更新已安装的 exe 拷贝,永远不会覆盖已经存在的
config.json/token,重复创建快捷方式只会覆盖同一个文件而不是叠加。每一步都是
独立的尽力而为——某一步失败(例如 COM 互操作不可用导致某个快捷方式没建成)
绝不会中止其余步骤,并且会把"做了什么/为什么没做成"清楚地打印出来。

**命令行文字反馈:** `beacon-widget.exe` 是 `WinExe`(没有控制台子系统),
所以从 PowerShell/cmd 运行 `--install`/`--uninstall` 时会附加到那个终端的
控制台(`AttachConsole`),这样上面这些输出——包括最后的
`== Install complete ==` / `== Uninstall complete ==`,或者失败时清楚的
`error:`/`note:` 提示行——才会真的显示出来。如果根本没有父控制台(例如从
资源管理器双击运行),这一步会按设计静默降级:不会弹出一个新的控制台窗口,
动作照常执行,只是不会有任何可见文字。退出码不受影响:成功为 `0`,失败为
非 `0`。

```powershell
& "...\beacon-widget.exe" --uninstall
# 连同已安装的 exe/图标拷贝一起删除:
& "...\beacon-widget.exe" --uninstall --purge
```

`--uninstall` 是 `--install` 的反向操作:移除开始菜单快捷方式和启动快捷方式。
**默认保留** `config.json`(以及任何已有的 sessions)——这是挂件自己的数据,
不是这次安装动作放上去的。加 `--purge` 才会额外删除
`%USERPROFILE%\.beacon\bin\` 下已安装的 exe/图标拷贝(以及如果因此变空的
`bin` 目录本身)。同样无需管理员权限,同样打印做了什么。`--uninstall` 不会
启动任何东西(安装后自动启动只发生在 `--install` 上)。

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

**挂件,无头模式,v2 polish 灯效自测:**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest-effects
```

针对一个 `LampEffectsState` 实例喂入一段脚本化的 (会话记录, 前一次灯态,
这一次灯态, 时刻) 序列——同样没有窗口/Dispatcher——验证:绿灯确认脉冲的
ts-delta 触发条件(首次现身不触发、轮询抖动不触发、真正的 ts 前进才触发)、
入场脉冲(灭→亮触发,且不与绿灯确认脉冲重复触发同一次转变)、红灯升级的
`red_escalate_minutes` 阈值(刚进入 waiting 不升级、满 5 分钟后升级、`0` 时
永不升级)、**以及**(v2 收尾 Pass C)空闲心跳的纯函数判断——全灭+开启→
true、全灭+关闭→false、非全灭→false、**以及**全灭+开启但
`anyHealthySource=false`→false(空闲心跳与边框健康度的耦合修复)。打印每一步
的结果 JSON 外加逐步 `pass` 和一个整体 `allPass`;退出码非 0 表示至少一步
失败。验证的是上文 [`lamp-semantics.md`](lamp-semantics.md)"灯效增强(v2
polish)"和"空闲心跳与边框健康度的耦合"两节。

**挂件,无头模式,边框健康度状态机自测(v2 收尾 Pass C):**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest-border-health
```

针对一个 `BorderHealthState` 实例喂入一段跨 2 个虚构 source 的脚本化轮询
序列——同样没有窗口/Dispatcher——验证:随着 source 失败/恢复而出现的
`Healthy`→`Degraded`→`Blackout`→`Degraded`→`Healthy` 转换;去抖动(一个
source 要连续失败满 `border_health_debounce_failures` 次才会被判定为宕机——
中间某次轮询报告的是 `TimingOut`,还不是 `CommittedDown`);立即恢复(下一次
轮询一旦成功,就立刻清除 `CommittedDown`,恢复方向上不去抖动);被禁用的
source 即便"失败"也永远不算宕机;以及 `border_health_enabled: false` 会
强制 `Healthy`/`AnyHealthySource: true`,与实际的 source 健康度无关(总开关)。
打印每一步的结果 JSON 外加逐步 `pass` 和一个整体 `allPass`。验证的是上文
[`lamp-semantics.md`](lamp-semantics.md)"挂件边框健康度"一节。

**挂件,无头模式,状态感知过期自测(v2 收尾 Pass B):**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest-staleness
```

往一个临时草稿目录写入真实的会话文件(绝不触碰真正的
`%USERPROFILE%\.beacon\sessions`——`SessionStore.Load` 接受一个显式的目录
参数),然后跑与实盘完全相同的 `SessionStore.Load`/`LampReducer.Reduce`
路径,验证:默认配置(`stale_minutes=15`、`drop_minutes=20`、
`working_max_minutes=720`)下,一个 300 分钟前的 `working` 记录既不会被
删除也仍然计入绿灯(这正是本次要修的那个 bug 的反面验证);一个 800 分钟前
的 `working` 记录(超过 `working_max_minutes`)会被删除;`waiting`/
`bg_done` 分别在 10 分钟/25 分钟时表现为"仍在计入"/"按 `drop_minutes` 删除
"——不受 `working` 专属豁免的影响;以及 `working_max_minutes=0`(永不过期)
时,一个约 69 天前的 `working` 记录依然不会被删除。打印每个场景的结果 JSON
外加一个整体 `pass`。验证的是
[`lamp-semantics.md`](lamp-semantics.md)"状态感知的过期"一节。

**挂件,无头模式,注意力队列自测:**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest-queue
```

验证队列的分组、排序、跳转条件,以及 `alive` 对过期的影响。另有四个
检查用的命令:

| 命令 | 作用 |
|---|---|
| `--render-queue <sessions-dir> <out.png>` | 把一个 sessions 目录的队列画成 PNG |
| `--render-menu <out.png>` | 把设置菜单画成 PNG |
| `--render-tip <sessions-dir> <out.png>` | 把悬停提示画成 PNG |
| `--focus-pane <distro> <session> <pane>` | 切到一个 zellij pane,不提窗口 |

`--render-*` 末尾加 `zh` 用中文,`--render-queue` 加 `guide` 展开灯语说明。

**挂件,无头模式,挂件尺寸(`scale`)自测:**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest-scale
```

不依赖窗口/Dispatcher,验证浮动挂件的尺寸倍数逻辑:
`BeaconConfig.NormalizeScale` 的钳制(0 与 0.5 → 1.0、11 → 10.0、
NaN/±Infinity → 1.0,区间内的 1/2/5/10 原样透传)、Size 子菜单的预设集合
恰好是 `{1, 2, 5, 10}`(`MainWindow.ScalePresets`),以及缩放后的窗口尺寸
计算(`MainWindow.ScaledWindowSize`:82x30 DIP 的基准外壳 → 2x 时 164x60、
10x 时 820x300,越界输入被收敛为 82x30 / 820x300)。打印每个用例的结果
JSON 外加一个整体 `allPass`;失败时向 stderr 打印 `FAIL <label>` 并以非 0
退出。全是有限 double 上的纯数学,所以——和下面的 `--selftest-install`
一样——在非 Windows 的构建/开发机上跑也有意义。验证的是
[`lamp-semantics.md`](lamp-semantics.md)"挂件尺寸(scale)"一节。

**挂件,无头模式,`--install`/`--uninstall` 路径逻辑自测:**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest-install
```

只验证纯路径/字符串层面的逻辑(`--no-autostart`/`--no-launch`/`--purge` 的参数解析、
"当前正在运行的 exe 路径是否等于已安装路径"这一幂等判断、以及安装计划里
每个路径是否落在预期的父目录下)——**不写任何文件、不创建任何快捷方式、
不发起任何 COM 调用**,所以哪怕在非 Windows 的构建/开发机上跑这条自测也
有意义,不像上面几个 `--selftest*` 那样必须在真正的 Windows 上才有意义。
验证的是上文"挂件自装"一节描述的路径规划,不覆盖实际的文件拷贝/快捷方式
创建本身(那部分只能在真正的 Windows 上手动验证 `--install`/`--uninstall`
本身来确认)。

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
  | BEACON_TOAST=off bash adapters/claude/hook.sh
```

这会写入/更新 `<profile>\.beacon\sessions\abc123def456.json`(状态为
`working`),并且不会触发任何 toast(`BEACON_TOAST=off` 会覆盖配置里的
设置,仅对这一次测试运行生效)。可以接着尝试:

- 一个带 `"notification_type":"permission_prompt"` 的 `Notification` 载荷(`state` →
  `waiting`,`reason` → `permission`)。`idle_prompt` 不会改动已有 `reason` 的
  `waiting`、`bg_done` 或 `idle`。
- 一个带 `"last_assistant_message"` 的 `Stop` 载荷(`state` → `waiting` /
  `phase_done`,`msg` 会被填入)。最后一行写成 `⏳ …` 得到 `working` / `pending`,以
  `🦀` 结尾得到 `idle`;载荷里带 `"background_tasks"` 且有 `running` 项则为
  `working` / `background`。
- 在主回合进行中发一个带 `"agent_id"` 的 `SubagentStart`,再发 `Stop`,最后发同一
  `agent_id` 的 `SubagentStop`(`state` 依次为 `working`、`working`、`bg_done`)。没有
  先发 `SubagentStart` 的 `SubagentStop` 不改变任何东西。
- 一个 `PreToolUse`(或 `PostToolUse`)载荷——保活 keep-alive(v2 收尾
  Pass B),例如:
  ```bash
  echo '{"hook_event_name":"PreToolUse","session_id":"abc123def456"}' \
    | BEACON_TOAST=off bash adapters/claude/hook.sh
  ```
  会重新盖 `abc123def456.json` 的 `ts` 戳,但 `state`/`who`/`task`/`msg`
  全部保持不变——对比这次调用前后的 `ts` 字段即可验证。
- 一个 `SessionEnd` 载荷——已关闭会话的僵尸问题修复,例如:
  ```bash
  echo '{"hook_event_name":"SessionEnd","session_id":"abc123def456"}' \
    | BEACON_TOAST=off bash adapters/claude/hook.sh
  ```
  会直接删除 `abc123def456.json`(以及它在
  `${TMPDIR:-/tmp}/claude-beacon/agents/` 下的内部记录文件)——之后确认
  sid 文件确实已经消失。完整自动化版本见 `tests/run.sh`(运行
  `bash tests/run.sh`),它在一个隔离的沙箱目录里跑完整套序列。

……借此观察读-合并-写流程如何在所有事件之间保留 `task`,以及
[`lamp-semantics.md`](lamp-semantics.md)中的完整转换表如何逐步演出。可以
设置 `BEACON_DEBUG=1` 后查看 `${TMPDIR:-/tmp}/claude-beacon/debug.log`,获取 hook 收到的
每个原始载荷(默认关闭),以及在真正触发 toast 时查看
`${TMPDIR:-/tmp}/claude-beacon/ps.log` 获取 toast 子进程的输出。

**原生 Windows hook,干跑测试**(思路相同,不涉及 WSL):

```powershell
'{"hook_event_name":"UserPromptSubmit","session_id":"abc123def456","cwd":"C:\repos\helm","agent_type":"nikita","prompt":"build the beacon traffic light widget"}' |
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File adapters\claude\hook.ps1
```

(先设置 `$env:BEACON_TOAST = "off"` 以抑制这次测试运行的 toast。)会写入/
更新 `%USERPROFILE%\.beacon\sessions\abc123def456.json`。接着可以尝试
`Notification`/`Stop`/`SubagentStart`/`SubagentStop` 载荷(与上面 bash 示例
相同的形状)。`hook.ps1` 用的是较早的规则,结果会不同,见
[`event-schema.md`](event-schema.md)"两个 hook 变体的对等关系"。
可以查看 `%TEMP%\claude-beacon\debug.log` 获取原始的每载荷日志。

**安装脚本干跑测试(不触碰你真实的 settings.json):**
`adapters/claude/install.sh`/`uninstall.sh`(含 `--dev`)以及
`windows/install-hook.ps1`/`windows/uninstall.ps1` 都支持一个
`CLAUDE_SETTINGS_FILE`(bash)/`$env:CLAUDE_SETTINGS_FILE`(PowerShell)环境
变量覆盖,你可以借此指向一份草稿 JSON 文件而不是你真实的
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
│   ├── attention-queue.md / .en.md  注意力队列与跳转:分组、支持范围、排查
│   ├── config.md / .en.md           配置项参考(含 v2 Phase 1 的 sources 键)
│   ├── install.md / .en.md          本文档:两种拓扑、前置条件、安装/卸载、挂件构建、手动测试、仓库目录结构
│   ├── event-schema.md / .en.md     权威的每会话 JSON 契约 + 填充它的 hook 事件(含 v2 Phase 1 的 source/host 字段)
│   ├── architecture-v2.md / .en.md  v2 架构(Phase 1、Phase 2 已实现,见下)
│   ├── serve.md / .en.md            v2 Phase 1(已实现):beacon-serve 只读 HTTP 服务参考
│   └── deploy-runbook.md / .en.md   面向 AI agent 的从零部署 + 自检手册(2026-07 wrap-up)
├── adapters/                      2026-07 wrap-up:按工具分层的生产者栈——唯一对具体工具有感知的部分(见 docs/architecture-v2.md"adapters/ 分层")
│   ├── _lib/                     共享的、对工具无感知的核心
│   │   ├── beacon-adapter.sh    bash 版共享库(win-profile 解析、sessions_dir/config_path 解析、调用共享引擎、发 toast)
│   │   ├── beacon-adapter.ps1   PowerShell 版共享库(函数 Invoke-BeaconAdapterEvent)
│   │   ├── beacon_adapter_engine.py   状态机引擎——sid 文件原子读-合并-写、working/waiting/bg_done/idle 状态机;只认归一化 envelope,不认识任何具体工具
│   │   ├── beacon_host.py       Python 生产者共用的主机侧功能:日志、Windows profile 查找、sessions 目录、toast
│   │   └── focus-pane.sh           在 zellij 里切到指定 pane,供挂件跳转调用
│   ├── claude/                   Claude Code 的 adapter
│   │   ├── hook.sh              WSL 端——settings.json 绑定的文件;启动 hook.py
│   │   ├── hook.py              每个事件一个进程:payload -> translate.py -> engine -> sid 文件(+ toast)
│   │   ├── translate.py         把 Claude Code 的 8 个事件翻译成 envelope,唯一存放 Claude quirks(`<task-notification>` 忽略规则等)的地方;beacon-serve 的 ingest 也加载它
│   │   ├── hook.ps1             原生 Windows 端——同样的 8 个事件,规则停留在较早版本(见 docs/event-schema.md)
│   │   ├── install.sh           WSL 端 settings.json 绑定(生产模式由 install-adapter.sh 驱动;--dev 直接绑定仓库路径,不会自动运行)
│   │   ├── uninstall.sh         反向操作
│   │   └── README.md            Claude 的事件->op 映射 + quirks
│   └── TEMPLATE.md               给新工具写 adapter 的指南 + 最小骨架
├── serve/                         v2 Phase 1(已实现,见 docs/serve.md)
│   ├── beacon_serve.py           HTTP 服务:只读地暴露一台生产者主机的本地 sessions 目录(GET /sessions,bearer token 鉴权),并在只限本机的 listener 上接收本机自己的事件(POST /event/claude);纯 Python 3 标准库
│   └── run-beacon-serve.sh       薄封装启动脚本
├── install/                       2026-07 wrap-up:serve 与 adapter 分开安装(见上文"生产者安装")——把生产者栈从仓库拷贝到稳定的 $BEACON_HOME 安装目录,替代直接绑定/运行仓库路径
│   ├── install-serve.sh          只装 beacon-serve(与工具无关,一台主机一次):拷贝运行时文件到 $BEACON_HOME/bin/、生成 token、写 systemd 用户单元;上线步骤只打印,不自动执行
│   ├── install-adapter.sh <tool> 通用的每工具分发器:拷贝 adapters/_lib/* + adapters/<tool>/hook.* 到 $BEACON_HOME/bin/adapters/,然后跑 adapters/<tool>/install.sh 做工具专属的绑定
│   ├── install-producer.sh       薄封装 = install-serve.sh + install-adapter.sh claude(常见单机 WSL 场景)
│   ├── uninstall-serve.sh        反向操作 install-serve.sh:停用+删除 systemd 单元、删除 beacon-serve 的运行时拷贝;默认保留 sessions/ 和 token,--purge 连它们一起删除
│   ├── uninstall-adapter.sh <tool>  反向操作 install-adapter.sh <tool>:跑 adapters/<tool>/uninstall.sh 解绑,再删除对应的运行时拷贝(保留共享的 adapters/_lib/)
│   └── uninstall-producer.sh     薄封装 = uninstall-adapter.sh claude + uninstall-serve.sh
├── tests/                         adapter 回归测试套件(仅 bash + python3,Linux/WSL)——把合成载荷喂给真实的 adapters/claude/hook.sh,写入一个隔离沙箱(mktemp 出的 sessions 目录 + mktemp 出的 TMPDIR,绝不碰真正的 ~/.beacon/sessions),校验产出的 sid 文件 JSON;运行方式:`bash tests/run.sh`
│   ├── run.sh                    入口脚本——PASS/FAIL 汇总,任何一项失败则非零退出
│   └── assert_sid.py             辅助脚本:读取一份 sid 文件 JSON 记录,校验 key=val 期望值
└── windows/
    ├── beacon-widget/             挂件:编译型 C# WPF 应用(源码,非二进制)
    │   ├── beacon-widget.csproj  ApplicationIcon + 内嵌的 beacon.ico 资源 + ApplicationManifest
    │   ├── app.manifest           Per-Monitor-V2 高 DPI 感知声明(见 docs/lamp-semantics.md"高 DPI")
    │   ├── beacon.ico             应用图标 -- exe/任务栏/Alt-Tab/标题栏(见上文"挂件端")
    │   ├── Dockerfile              容器化的自包含单文件 win-x64 发布构建(见上文"挂件端")
    │   ├── .dockerignore
    │   ├── Program.cs             入口点、单实例互斥锁、--selftest* 无头模式(含 v2 polish 新增的 --selftest-effects/--selftest-install、v2 收尾 Pass B 新增的 --selftest-staleness,v2 收尾 Pass C 新增的 --selftest-border-health,以及挂件尺寸倍数的 --selftest-scale)、--install/--uninstall 挂件自装(含 Pass C 的"停掉正在运行的实例后重试"逻辑,见上文"挂件自装")
    │   ├── MainWindow.cs          三色灯 WPF 窗口、轮询/闪烁计时器、防抖接线、设置菜单、mode/working-effect/background-opacity/border/off-style 的应用、窗口位置持久化、v2 polish 灯效(绿灯确认脉冲/入场脉冲/红灯升级/空闲心跳)的实际渲染,以及(v2 收尾 Pass C)边框健康度状态的脉动渲染 + Sources 子菜单的健康度小图标
    │   ├── TrayIcon.cs             系统托盘呈现:按 tray_style 分为 combined(一个迷你三色灯图标)或 separate(3 个独立的全尺寸单灯图标)-- 使用原始 Shell_NotifyIcon P/Invoke,而非 System.Windows.Forms;共享设置菜单,在任意图标上都会在经过 DPI 校正的光标位置打开;灯背后有深色外壳衬底 + 镶边,让灭灯在任何任务栏颜色下都清晰可辨;v2 polish 新增 redEscalated 参数(红灯升级的更亮"点亮"色)
    │   ├── LampReducer.cs         纯归纳函数:会话 + 当前时间 + 配置 -> 三盏灯的状态 + 标签(依据 working/waiting/bg_done 判断;v2 Phase 1 新增 tagHostSource,给多 source 场景的标签加 [host/source] 前缀;v2 收尾 Pass B 起"活跃"判定改为状态感知,working 会话不再用 stale_minutes,见 Staleness.cs)
    │   ├── LampEffectsState.cs    v2 polish(已实现):跨轮询的灯效追踪(绿灯确认脉冲的 ts-delta、红灯升级的 first-seen-red 时钟),LampReducer 本身是无状态单次归纳、故意不做这部分,由这个类单独承担;可脱离窗口/Dispatcher 单测(见 --selftest-effects);v2 收尾 Pass C 给 ShouldShowIdleHeartbeat 加了 anyHealthySource 门控参数(空闲心跳与边框健康度的耦合修复)
    │   ├── BorderHealthState.cs   v2 收尾 Pass C(已实现):外壳边框的聚合可达性通道,与三盏灯正交——按 source(本地目录模式下则是那个隐式的单一本地 source)去抖动追踪健康度,归纳成 Healthy/Degraded/Blackout;同时驱动 MainWindow.ApplyBorderHealth(边框脉动)和空闲心跳的门控信号;可脱离窗口/Dispatcher 单测(见 --selftest-border-health)
    │   ├── SessionStore.cs        读取/解析会话文件,执行 drop_minutes 清理(v2 收尾 Pass B 起改为状态感知,working 会话改用 working_max_minutes,见 Staleness.cs);v2 Phase 1 新增 FilterFresh()(同样的新鲜度过滤,但不删除文件,供 HTTP sources 路径复用);v2 收尾 Pass C 给 Load() 新增一个带 `out bool ok` 的重载(本地目录模式的边框健康度信号)
    │   ├── Staleness.cs           v2 收尾 Pass B 新增:working 会话专属的过期/删除 cutoff(working_max_minutes,而非 stale_minutes/drop_minutes)的唯一判断逻辑,供 SessionStore.Load/FilterFresh 和 LampReducer.Reduce 三处共用,不会出现不一致(见 docs/lamp-semantics.md"状态感知的过期")
    │   ├── AttentionQueue.cs      会话列表 -> 队列行(分组、排序、文字;纯函数,见 --selftest-queue)
    │   ├── QueueWindow.cs         队列窗口(见 docs/attention-queue.md)
    │   ├── PaneJumper.cs          点击队列行后提窗口、切 zellij pane
    │   ├── MenuTheme.cs           右键菜单的深色圆角样式
    │   ├── StripTip.cs            灯条的悬停提示
    │   ├── LampGuide.cs           队列窗口底部的灯语说明
    │   ├── Loc.cs                 界面文字的中文翻译与语言选择
    │   ├── HttpSourcePoller.cs    v2 Phase 1(已实现):轮询 config 里的 sources 列表(GET {url}/sessions,bearer token),按 host+sid 合并;per-source degrade -- 见 docs/architecture-v2.md
    │   ├── BeaconConfig.cs        config.json 加载器(容忍注释/尾随逗号),含默认值 + mode/working_effect/background_opacity/border/off_style/窗口位置/sources(v2 Phase 1)/绿灯确认脉冲/入场脉冲/红灯升级分钟数/空闲心跳(v2 polish) + ConfigTemplateJson(带注释模板的唯一权威副本,也以 beacon.config.example.json 的形式提供)+ EnsureConfigFileExists()(首次运行模板写入)+ SaveMode()/SaveWindowPosition() 写入器 + Darken()(off_style="tinted" 的颜色计算)+ Brighten()(red_escalate_minutes 的颜色计算,v2 polish)
    │   ├── SessionRecord.cs       每会话 JSON 的形状(见 docs/event-schema.md"契约";v2 Phase 1 新增 source/host 字段 + ApplyDefaults() 回填)
    │   ├── Debouncer.cs           通用的最短保持时间辅助类
    │   ├── VirtualDesktopPin.cs   尽力而为的"固定到所有虚拟桌面"实现(未文档化的 COM,完全隔离 -- 绝不会阻塞/让挂件崩溃;见 docs/lamp-semantics.md"固定到所有虚拟桌面")
    │   └── publish/                构建产物(已在 git 中忽略) -- beacon-widget.exe 落在这里
    ├── install.ps1                挂件登录启动快捷方式创建器,指向已构建的 exe(不会自动运行)
    ├── install-hook.ps1           把 Beacon 合并进 Windows 的 settings.json,原生拓扑专用(不会自动运行)
    └── uninstall.ps1              移除 Beacon 在 Windows settings.json 中的条目 + 启动快捷方式(不会自动运行)
```

## 构建/安装相关的设计决策

- **命名方案:角色通过目录路径表达,而不是文件名前缀。** 2026-07 wrap-up
  之前,文件名本身携带角色前缀(`beacon-hook.sh`);现在角色由
  `adapters/<tool>/` 这一层目录表达,文件名本身只需要说清楚"是哪个平台的
  这一份实现"——`hook.sh`(bash/WSL)、`hook.ps1`(PowerShell)。挂件仍然
  是独立的一棵子树(`windows/beacon-widget/` 构建出 `beacon-widget.exe`),
  与 adapter 完全不共享命名空间——这也是"adapter 是唯一对工具有感知的部分"
  这条原则在文件系统上的自然结果。
- **hook 接入以"文档化手动方式"为先,安装脚本是可选补充。** 上文"安装"
  一节里的首选路径是把 hook 的 JSON 代码块直接粘贴进 `settings.json`;
  合并式安装脚本(`adapters/claude/install.sh --dev`、
  `windows/install-hook.ps1`,或生产环境的 `install/install-adapter.sh`)
  作为次要的、可选的一键式替代方案保留。理由:让整个设置过程保持透明和
  简单——你(或者你在指挥的一个 AI)能看到、也能编辑究竟往你自己的
  `settings.json` 里添加了什么,而不是把这件事交给一个脚本在看不见的地方
  完成。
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
