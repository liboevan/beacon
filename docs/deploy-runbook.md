# 部署手册(面向 AI agent)

> English: [English version](deploy-runbook.en.md)

这是写给一个**首次落地在某台新主机上、零先验上下文的 AI agent** 的手册:
照着这份文档,从零把 Beacon 的生产者栈(`beacon-serve` + 每个 agent 工具的
adapter)部署完,并自我验证成功。挂件(widget)是另一个独立的消费者,不在
本文档范围内——见 [`install.md`](install.md)"挂件端"一节。

架构背景见 [`architecture-v2.md`](architecture-v2.md);逐条命令的完整参考
见 [`install.md`](install.md)"生产者安装"一节和 [`serve.md`](serve.md)。本
文档只负责把它们串成一条可以从头跑到尾、可自检的操作序列。

## 决策树:这台主机要做什么?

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

## 精确的操作顺序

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

## 沙盒里验证这两个脚本本身:`--no-systemctl`(重要,已经出过两次真实事故)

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

## 自我验证(AI 可以自己跑这几条)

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
# working/waiting/bg_done 之一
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

## 可达性:提醒人类去做(Beacon 自己不管这个)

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

## 验收标准

这份手册被认为是"完整的",当且仅当:一个此前对 Beacon 毫无了解的 AI
agent,只凭这份文档(不需要额外去读 install.md 的每一行细节,虽然那是更
完整的参考),就能把 `beacon-serve` + 至少一个 adapter 部署到一台新主机上,
并且用上面"自我验证"一节的几条检查确认部署成功。
