# 部署手册(面向 AI agent)

> English: [English version](deploy-runbook.en.md)

这是写给一个**首次落地在某台新主机上、零先验上下文的 AI agent** 的手册:
照着这份文档,从零把 Beacon 部署完并自我验证成功。Beacon 有**两种部署
模式**,同一套代码、不分叉——先用下面的"模式决策树"选出这台主机该用哪一
种,再跳到对应的分支照做:

- **A. serve 模式(多主机 / 可远程查看)**:生产者栈(`beacon-serve` + 每个
  agent 工具的 adapter),挂件通过 HTTP 轮询 `sources`。这就是本手册原本的
  全部内容。
- **B. file 模式(最简单,单机,不跑 serve)**:hook 直接把每会话 JSON 写进
  挂件本地读取的 sessions 目录,挂件 `sources:[]`。**完全不需要
  `beacon-serve`。**

架构背景见 [`architecture-v2.md`](architecture-v2.md);逐条命令的完整参考
见 [`install.md`](install.md)和 [`serve.md`](serve.md)。本文档只负责把它们
串成一条可以从头跑到尾、可自检的操作序列。

## 模式决策树(从这里开始)

同一套代码,两种部署模式。动手跑任何命令之前,先回答:

```
1. 你需要从【另一台机器】查看会话吗?
   (挂件跑在与 Claude Code 不同的主机上)
   ├─ 是 → 模式 A(serve 模式)。beacon-serve + adapter + 挂件
   │        sources:[{url,token}]。跳到下面"A. serve 模式"。
   └─ 否 → 模式 B(file 模式)。最简单,单机,不跑 beacon-serve。
            再回答第 2 题:

2.(仅模式 B)Claude Code 跑在原生 Windows 上,还是 WSL 里?
   ├─ 原生 Windows → b1:绑定 hook.ps1,直接写
   │                  %USERPROFILE%\.beacon\sessions。
   └─ WSL          → b2:绑定 hook.sh,并在命令前加
                      BEACON_TRANSPORT=windows-mount,跨文件系统写到
                      C:\Users\<user>\.beacon\sessions。
   两种情况都是:挂件 sources:[],不装 beacon-serve。跳到下面"B. file 模式"。
```

一句话记忆:**要不要跨机器看** = A 还是 B;**Claude Code 在 Win 还是 WSL** =
b1 还是 b2。

---

## A. serve 模式(多主机 / 可远程查看)

本分支部署 Beacon 的**生产者栈**(`beacon-serve` + 每个 agent 工具的
adapter),并自我验证成功。挂件(widget)是另一个独立的消费者,在这个模式
下通过 HTTP 轮询你配置的 `sources`——挂件本身的构建/运行见
[`install.md`](install.md)"挂件端"一节,`sources` 配置见 [`serve.md`](serve.md)
"挂件侧怎么接"。

### 决策树:这台主机要做什么?

```
这台主机跑不跑至少一个 agent 工具(Claude Code、以后的其他工具)?
├─ 是 → 这台主机是一个"生产者"主机:
│        1. 跑一次 install-serve.sh(每台生产者主机只需要一次,
│           不管这台主机上跑几个 agent 工具)
│        2. 对这台主机上跑的【每一个】agent 工具,各跑一次
│           install-adapter.sh <tool>(Claude Code 就是
│           install-adapter.sh claude;新工具见
│           adapters/TEMPLATE.md)
│        3. 上线(systemctl 三条命令,见下文)
│        4. 自检(见下文"自我验证")
│
└─ 否,这台主机只是用来看灯的(Windows,跑挂件)→
         不在本文档范围内,见 install.md"挂件端"一节
```

一台主机上可以有 **1 个或多个** agent 工具同时在跑(例如同一台 WSL 主机上
既跑 Claude Code 又跑将来的另一个工具)——`install-serve.sh` 只需要跑一次,
`install-adapter.sh <tool>` 则对每个工具各跑一次,彼此独立、互不影响。

### 精确的操作顺序

以下命令假设这是一台全新的 Linux/WSL 主机,还没有克隆过这个仓库。

```bash
# 1. 克隆仓库(源码位置本身不重要——装好之后仓库只是源码,不再是运行时,
#    见 install.md"生产者安装"的"源码 == 运行时"风险说明)
git clone <this-repo-url> beacon
cd beacon

# 2. 装 beacon-serve(每台生产者主机一次)
bash install/install-serve.sh
# 做的事情:拷贝 beacon_serve.py 到 $BEACON_HOME/bin(默认 ~/.beacon/bin)、
# 生成/保留 bearer token(chmod 600)、写 systemd 用户单元(默认绑定
# 0.0.0.0:7691)。只写文件,不会自动上线。

# 3. 对每一个这台主机要跑的 agent 工具,装一次 adapter
bash install/install-adapter.sh claude
# 做的事情:拷贝 adapters/_lib/*(共享核心)和 adapters/claude/hook.*
# 到 $BEACON_HOME/bin/adapters/,然后跑 adapters/claude/install.sh 把
# ~/.claude/settings.json 的 8 个事件(UserPromptSubmit/Notification/Stop/
# SubagentStart/SubagentStop/PreToolUse/PostToolUse/SessionEnd——中间两个
# 是保活 keep-alive,见 adapters/claude/README.md"Keep-alive";SessionEnd
# 是已关闭会话的僵尸问题修复)合并绑定到装好的 hook.sh 路径。
#
# 如果这台主机还跑另一个 agent 工具,再跑一次:
#   bash install/install-adapter.sh <another-tool>

# 4. 上线——需要人确认的独立步骤,以上两步都只打印这几条命令、不会替你执行:
systemctl --user daemon-reload
systemctl --user enable --now beacon-serve
loginctl enable-linger "$USER"   # 让 beacon-serve 在你登出后依然继续跑

# 5. 自我验证——见下文
```

### 沙盒里验证这两个脚本本身:`--no-systemctl`(重要,已经出过两次真实事故)

`install/install-serve.sh` 和 `install/uninstall-serve.sh` 的 `$BEACON_HOME`/
`$SYSTEMD_USER_UNIT_DIR` 只重定向**文件路径**——`systemctl --user` 调用本身
**永远**指向真实的用户 systemd 会话,不受任何环境变量影响。这已经在测试
过程中真实地停掉/禁用过两次线上的 `beacon-serve.service`。

如果你是一个在验证/自检这两个脚本本身(而不是真的要上线/下线)的 AI
agent:**永远先加 `--no-systemctl`**——两个脚本都接受这个参数,文件操作
(拷贝、写 unit 文件、purge)照常执行,但每一处 `systemctl --user` 调用都会
被跳过,只打印"本来会跑哪条命令"。例如:

```bash
BEACON_HOME=/tmp/beacon-scratch bash install/install-serve.sh --no-systemctl
BEACON_HOME=/tmp/beacon-scratch bash install/uninstall-serve.sh --no-systemctl --purge
```

如果要跑一个会*间接*调用 `systemctl` 的脚本(它自己没有 `--no-systemctl`
开关),改用 PATH 上的一个假 `systemctl` shim(一个只记录参数、直接
`exit 0` 的脚本),并且用 `which systemctl` 确认它排在真实 systemctl 前面
再动手。

只有在你真的、刻意要让这台主机的 `beacon-serve` 上线或下线时,才不加
`--no-systemctl`、跑第 4 步打印出来的那三条真实 `systemctl`/`loginctl` 命令
(或 uninstall 脚本真正执行 disable/daemon-reload)。

### 自我验证(AI 可以自己跑这几条)

**1. `beacon-serve` 活着、鉴权工作正常:**

```bash
TOKEN=$(cat ~/.beacon/token)
curl -s -o /dev/null -w "%{http_code}\n" -H "Authorization: Bearer $TOKEN" \
  http://127.0.0.1:7691/sessions
# 期望:200
```

如果不是 200:先确认第 4 步的三条 `systemctl`/`loginctl` 命令确实跑过
(`systemctl --user is-active beacon-serve` 应该显示 `active`),再确认
token 值抄对了(`~/.beacon/token` 的内容必须和 `curl` 里用的完全一致)。

**2. 一个真实的 agent 回合之后,sessions 目录里出现了新文件:**

```bash
ls ~/.beacon/sessions/
# 跑这个工具做一次真实的操作(比如问 Claude Code 一个问题)之后再看一次:
ls ~/.beacon/sessions/
# 期望:多出一个新的 <session_id>.json 文件,内容里 state 是
# working/waiting/bg_done/idle 之一
cat ~/.beacon/sessions/*.json | tail -c 500
```

如果装的是 Claude Code adapter 而且暂时没有真实会话可用,也可以手动喂一条
干跑事件来验证 adapter 本身工作正常(不需要真的跑一次 Claude Code 回合)——
见 [`install.md`](install.md)"手动测试"一节的干跑示例。

**3. 跨主机的挂件真的能连上(如果这是一次远程可观测部署):**

在挂件所在的机器上(通常是 Windows),针对这台生产者主机的地址跑同样的
`curl`(或 PowerShell 的 `Invoke-WebRequest`)等价检查:

```powershell
$token = "<粘贴 ~/.beacon/token 里的值>"
Invoke-WebRequest -Uri "http://<这台生产者主机的地址>:7691/sessions" `
  -Headers @{ Authorization = "Bearer $token" }
# 期望:StatusCode 200
```

如果连不上——见下文"可达性:提醒人类去做"一节,这一步失败几乎总是网络
可达性问题,不是 Beacon 自身的配置问题。

### 可达性:提醒人类去做(Beacon 自己不管这个)

**Beacon 自己的职责止步于**:`beacon-serve` 绑定 `0.0.0.0` 并用 bearer
token 鉴权,挂件轮询你在 `sources` 里配置的地址。**真正让这个地址能被另一
台机器路由到,是人类自己的网络设置**,不是这个安装流程要解决的——但作为
跑这份手册的 AI,你应该在恰当的时候把下面这些**提醒给人类**,而不是假装
这一步不存在:

| 拓扑 | 需要人类做什么 |
|------|------------------|
| **WSL2 镜像(mirrored)网络模式** | WSL 的服务和 Windows 主机共享同一张网卡,但 Windows 自己的防火墙仍然会挡掉外部主机发来的入站连接,需要在 Windows 上(提权的 PowerShell)放行一条入站规则,例如: `New-NetFirewallRule -DisplayName "Beacon serve" -Direction Inbound -Protocol TCP -LocalPort 7691 -Action Allow` |
| **WSL2 NAT(默认)网络模式** | WSL 有自己的私有子网,Windows 主机本身能通过 `localhost`/`127.0.0.1` 转发访问到 WSL 里的服务(这也是为什么同机场景不需要额外配置),但**从另一台机器**访问就需要额外的端口转发/代理规则——这通常比切换到镜像模式更麻烦,值得提醒人类考虑改用镜像模式 |
| **原生 Linux(例如无头 NUC)** | 通常是直接可达的(同一张网卡),只需要确认发行版自己的防火墙(`ufw`/`firewalld` 等,如果启用了)放行 7691 端口 |
| **Tailscale / 其他 VPN** | 完全是人类自己搭建、自己维护的部分——Beacon 不知道、也不需要知道背后是不是 Tailscale;只要那个地址能路由到,`beacon-serve` 这一侧就不需要额外配置 |

不要替人类去改防火墙规则或者装 VPN——这一步永远是"提醒 + 给出具体命令",
由人类自己决定要不要执行、什么时候执行。

### 验收标准

这个 A 分支被认为是"完整的",当且仅当:一个此前对 Beacon 毫无了解的 AI
agent,只凭这份文档(不需要额外去读 install.md 的每一行细节,虽然那是更
完整的参考),就能把 `beacon-serve` + 至少一个 adapter 部署到一台新主机上,
并且用上面"自我验证"一节的几条检查确认部署成功。

---

## B. file 模式(单机,不跑 serve)

最简单的部署方式:Claude Code 和挂件在**同一台 Windows 机器**上,不需要
从另一台机器查看,因此**完全不装 `beacon-serve`**。hook 直接把每会话 JSON
写进挂件在本地读取的 sessions 目录(`%USERPROFILE%\.beacon\sessions`),挂件
以 `sources:[]` 运行——也就是它的本地目录模式(默认值,见
[`config.md`](config.md)"`sources`")。

**这个模式下不要装 `beacon-serve`。** 没有 HTTP 服务、没有 token、没有
systemd 单元、没有 `0.0.0.0` 绑定。如果你发现自己正要跑
`install-serve.sh`,说明你选错了模式——回到上面的"模式决策树"。

按第 2 题(Claude Code 跑在哪)选 b1 或 b2。

### b1 —— Claude Code 原生跑在 Windows 上(hook.ps1)

原生 Windows 的 hook 直接写 `%USERPROFILE%\.beacon\sessions`(没有 transport
开关——见 [`event-schema.md`](event-schema.md))。把它绑定进 Windows 自己的
`%USERPROFILE%\.claude\settings.json`——要么手动粘贴 [`install.md`](install.md)
"路径 B"里那段 8 事件配置块(推荐的手动方式),要么跑那个可选的安装脚本:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\path\to\beacon\windows\install-hook.ps1"
```

生产者一侧到此为止,没有 `beacon-serve`。

### b2 —— Claude Code 跑在 WSL 里(hook.sh,windows-mount)

WSL 的 hook 默认写一个 WSL **本机本地**目录(那是给 serve 模式用的)。file
模式下你想让它跨文件系统写到挂件读取的那个 Windows sessions 目录,所以要在
绑定上设置 `BEACON_TRANSPORT=windows-mount`。把它绑定进 WSL 的
`~/.claude/settings.json`,在命令前面加上这个环境变量:

```json
{
  "hooks": {
    "UserPromptSubmit": [
      { "hooks": [ { "type": "command", "command": "BEACON_TRANSPORT=windows-mount /path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "Notification": [
      { "hooks": [ { "type": "command", "command": "BEACON_TRANSPORT=windows-mount /path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "Stop": [
      { "hooks": [ { "type": "command", "command": "BEACON_TRANSPORT=windows-mount /path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "SubagentStart": [
      { "hooks": [ { "type": "command", "command": "BEACON_TRANSPORT=windows-mount /path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "SubagentStop": [
      { "hooks": [ { "type": "command", "command": "BEACON_TRANSPORT=windows-mount /path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "PreToolUse": [
      { "hooks": [ { "type": "command", "command": "BEACON_TRANSPORT=windows-mount /path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "PostToolUse": [
      { "hooks": [ { "type": "command", "command": "BEACON_TRANSPORT=windows-mount /path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "SessionEnd": [
      { "hooks": [ { "type": "command", "command": "BEACON_TRANSPORT=windows-mount /path/to/beacon/adapters/claude/hook.sh" } ] }
    ]
  }
}
```

(和 [`install.md`](install.md)"路径 A"是同样的 8 个事件;与 serve 模式唯一
的区别就是前面这个 `BEACON_TRANSPORT=windows-mount` 前缀,它把写入位置改到
`C:\Users\<user>\.beacon\sessions`——从 WSL 看即
`/mnt/c/Users/<user>/.beacon/sessions`——见 [`event-schema.md`](event-schema.md)
"sid 文件写入位置"。)生产者一侧到此为止,没有 `beacon-serve`。

想在没有真实会话时先验证 adapter 本身能不能写进那个 Windows 目录,可以喂一
条干跑事件(同 [`install.md`](install.md)"手动测试",但带上同一个前缀):

```bash
echo '{"hook_event_name":"UserPromptSubmit","session_id":"filemode-test","cwd":"/home/dev/projects/myrepo","agent_type":"nikita","prompt":"file mode smoke test"}' \
  | BEACON_TRANSPORT=windows-mount BEACON_TOAST=off bash /path/to/beacon/adapters/claude/hook.sh
# 之后确认 /mnt/c/Users/<user>/.beacon/sessions/filemode-test.json 出现了
```

### 挂件(b1 和 b2 都一样)

按 [`install.md`](install.md)"挂件端"一节构建并运行挂件。把 `sources` 保持
为默认的空列表——**不要**加任何 `{url,token}` 条目:

```json
"sources": []
```

`sources:[]` **就是** file 模式:挂件直接读本地的
`%USERPROFILE%\.beacon\sessions`,而不去轮询任何 HTTP source(见
[`config.md`](config.md)"`sources`",以及 `MainWindow.cs` 的本地目录分支)。

### B 模式自我验证(没有 curl / 没有 token——因为没有 serve)

**1. 一个真实回合之后,sessions 目录里出现了新文件:**

```powershell
Get-ChildItem "$env:USERPROFILE\.beacon\sessions"
# 跑一次真实的 Claude Code 回合之后再看一次——期望多出一个新的 <sid>.json,
# 内容里 state 是 working/waiting/bg_done/idle 之一。
```

(b1 和 b2 最终都把文件落在**同一个**目录里——这正是 b2 要用 windows-mount
的原因。)

**2. 挂件的灯亮了:** 让挂件跑起来(`sources:[]`),灯排会反映这个会话——
`working` 时是绿灯,回合结束进入 `waiting` 时是红灯。

这里**没有** `curl`/`Invoke-WebRequest` 检查:file 模式没有 HTTP 端点、也没有
token。如果你正伸手去找一个 bearer token 或者 7691 端口,说明你其实在 serve
模式(A),不是 file 模式。

### B 模式验收标准

file 模式被认为部署正确,当且仅当:绑定了一个 hook(b1 的 hook.ps1 / b2 的
hook.sh 带 windows-mount)、**没有**安装 `beacon-serve`、挂件以 `sources:[]`
运行,并且上面两条自我验证检查都通过。
