# Beacon v2 架构设计

> English: [English version](architecture-v2.en.md)

> **状态：v2 阶段一（Phase 1）和阶段二(Phase 2)均已实现（Phase 2 includes
> 这一轮 wrap-up：adapters/ 分层 + 拆分安装脚本 + AI 部署手册），在
> `v2-wrapup` 分支上，尚未合并进 `main`、尚未上线/部署。** 本文记录的是这一
> 版的目标架构；下面"分阶段推进"一节里的 Phase 1、Phase 2 条目都已经实现并
> 验证过（见 [`serve.md`](serve.md)"Phase 1 验证过什么"、本仓库的 Phase 2
> 验证记录，以及这一轮 wrap-up 的 adapter 拆分/parity 验证记录）。往后不再
> 用"Phase N"编号,而是列一份"未来候选项"清单(见文末)。本文其余部分
> （目标、核心原则、协议设计、可达性等）描述的是完整的目标形态，不是"哪些
> 已经做了"的清单——已实现范围以
> [`serve.md`](serve.md)、[`event-schema.md`](event-schema.md)"source/host"、
> [`config.md`](config.md)"sources"、[`deploy-runbook.md`](deploy-runbook.md)
> 为准。仍在跑的 v1 行为（单机、Windows 挂件 + WSL 或原生 Windows 上的
> Claude Code hook，`BEACON_TRANSPORT` 默认值之外的路径）见
> [`lamp-semantics.md`](lamp-semantics.md)（三色灯模型 + 每会话状态机）、
> [`install.md`](install.md)（两种主机拓扑、安装、仓库目录结构），以及仓库
> 根目录的 [`README.md`](../README.md)（项目整体概览）。
>
> **关于可达性的说明：** 真正让某个远程生产者的 `beacon-serve` 能被挂件所在
> 的机器访问到(Tailscale、其他 VPN、纯 LAN 路由/防火墙规则等)是 Evan 自己
> 的网络设置——除了这条说明之外，不属于 Beacon 自身代码/文档的范围。Beacon
> 自己做的事情止步于:`beacon-serve` 绑定 `0.0.0.0` 并用 bearer token 鉴权
> (Phase 2),挂件轮询你在 `sources` 里配置的任意地址。

## 目标

支持多个挂件同时观察**多台主机**上的会话——PC(WSL)、一台笔记本、一台
无头(headless)NUC——以及**多种 agent 工具**(不只是 Claude Code)。同时
让 `beacon-serve` 和挂件本身保持对具体工具无感知(tool-agnostic)。

## 核心原则:生产者栈跟随 agent 走

在每一台跑 agent 的机器上(不论是 WSL 还是普通 Linux),**生产者栈**都在
本机本地运行,与操作系统无关:

- 一个 **adapter**(`adapters/claude/` 就是 Claude Code 的 adapter),
  把该工具自己的生命周期事件归一化成统一的 Beacon 协议,并把每会话 JSON
  写入**本机本地**目录——不再跨文件系统写到 Windows 盘符下(v1 里 WSL 的
  hook 会写到 `/mnt/c/Users/<user>/.beacon/sessions/`;v2 里每台机器写自己
  本地的目录,不再有这一次跨文件系统的写入)。
- **`beacon-serve`**:一个很小的本地服务,读取这个目录,把状态通过
  HTTP 只读地暴露出来。在同一台主机上,它还可以直接接收 adapter 的事件,这样每个事件
  不用启动进程(见 [`serve.md`](serve.md)"Ingest")。

挂件是一个纯粹的消费者,与具体工具、具体主机都无关——它只认这一份协议。

### `adapters/` 分层(2026-07 wrap-up)

**唯一对具体工具有感知的组件是 adapter 本身**——`beacon-serve` 和挂件都对
具体工具无感知(tool-agnostic)。这条原则现在也体现在目录结构本身上:

```
adapters/
├── _lib/                共享的、对工具无感知的核心——sid 文件的原子读-合并-
│                         写、working/waiting/bg_done 状态机(main_turn +
│                         活跃子任务计数 + Notification/bg_done 规则)、绝不
│                         抛错的包装。beacon-adapter.sh(bash)+
│                         beacon_adapter_engine.py(状态机引擎)+
│                         beacon-adapter.ps1(PowerShell 版,函数
│                         Invoke-BeaconAdapterEvent)。不认识"Claude"、不认识
│                         "hook_event_name"——只消费一份工具无关的"归一化
│                         envelope"(见 beacon-adapter.sh 文件头的契约说明)。
├── claude/               Claude Code 的 adapter——hook.sh/hook.ps1(把 Claude
│                         Code 自己的 8 个事件翻译成 _lib 认识的
│                         envelope,唯一存放 Claude 专属逻辑的地方,例如
│                         `<task-notification>` 系统注入提示词的忽略规则)、
│                         install.sh/uninstall.sh(settings.json 绑定)、
│                         README.md(事件映射 + quirks)。
└── TEMPLATE.md           给新工具写 adapter 的指南 + 最小骨架(契约、状态
                          模型、绝不抛错规则、复用 _lib 的方式、checklist)。
```

新增一种工具(例如未来的 `reasonix`、`opencode`)只需要新增
`adapters/<tool>/`,复用 `adapters/_lib/` 里现成的状态机——不需要改
`beacon-serve` 或挂件的任何一行代码。安装侧对应拆分为
`install/install-serve.sh`(只装 `beacon-serve`,一台主机一次)+
`install/install-adapter.sh <tool>`(每个 agent 工具各装一次)——见
[`install.md`](install.md)"生产者安装"一节和
[`deploy-runbook.md`](deploy-runbook.md)完整的部署顺序。

## 协议(唯一需要标准化/版本化的东西)

每会话记录的核心部分:v1 字段加两个标识字段。之后新增的字段(`reason`、`ask`、
`since`、`name`、`pid` 等)见完整字段参考 [`event-schema.md`](event-schema.md):

```json
{
  "sid": "<session_id>",
  "source": "claude",
  "host": "pc-wsl",
  "who": "nikita #a1b2",
  "task": "traffic-light widget",
  "state": "working|waiting|bg_done|idle",
  "ts": 1737000000,
  "cwd": "/home/dev/projects/myrepo",
  "msg": "optional last-assistant snippet"
}
```

| 字段 | 含义 |
|-------|---------|
| `sid` | 会话 id(v1 字段,不变——见 [`event-schema.md`](event-schema.md)) |
| `source` | **新增。** 产生这条记录的 agent 工具:`claude` \| `mimo` \| `opencode` \| …… |
| `host` | **新增。** 产生这条记录的机器标识(例如 `pc-wsl`、`laptop`、`nuc`) |
| `who` / `task` / `state` / `ts` / `cwd` / `msg` | 来自 v1;`state` 后来增加了 `idle`(见 [`event-schema.md`](event-schema.md)) |

`beacon-serve` 和挂件都只按这份协议处理/展示数据——新增一种工具,只需要
新增一个能吐出同样协议的 adapter;新增一个平台,靠的是 `source`/`host` 这
两个字段让挂件去分组/打标签/扩展,而不需要改挂件本身的代码。

**v1 → v2 的兼容性**:`source`/`host` 是新增字段。旧的、不带这两个字段的
记录按后向兼容处理——缺失时按默认值补齐或就地推导(例如 `source` 默认为
`claude`,`host` 默认为本机主机名或 `localhost`),之后新增的字段也
都是可选的。

## beacon-serve

- 读取本机本地的 sessions 目录;`GET /sessions` 返回当前全部记录的 JSON
  数组。
- **鉴权**:bearer **token**。
- **绑定**:这个模块自身的裸机/手动运行默认值是 `127.0.0.1`(仅本机回
  环)。**已安装**的服务(`install/install-producer.sh` 生成的 systemd 单
  元)则默认绑定 `0.0.0.0`(v2 Phase 2)——每一张网卡,而不是某一张选定的
  网卡——这样才能通过 LAN 或你自己搭建的任何 VPN 访问到;此时 bearer token
  是唯一的访问控制边界(没有 IP 白名单)。如果想让某一次安装继续保持仅回
  环,可以在安装时通过 `BEACON_SERVE_HOST` 覆盖。完整的安全提示见
  [`serve.md`](serve.md)"绑定"一节。
- **Ingest,只限本机**。`127.0.0.1` 上的第二个 listener 接收本机 Claude Code 用
  `type: "http"` hook 发来的事件,在进程内用 adapter 自己的翻译和共享 engine 处理。
  agent 和 `beacon-serve` 在同一台机器上时,这是快路径;没有 `beacon-serve` 的主机
  仍然走 command hook。两条路径写出的记录相同。
- **对消费者只读**。消费者发来的任何请求都不会写入/删除 sessions 目录里的东西。
  残留的会话文件由生产者一侧的 engine 回收(见 [`event-schema.md`](event-schema.md)"hook 内部记录"),本地目录模式下
  挂件的 `SessionStore.Load` 也会按 `drop_minutes` 清理。没有挂件的无头主机,
  只要还有事件到达,也会被清理。
- **传输方式:先做 HTTP 轮询。** 挂件按固定间隔对每个 source 发 `GET`。
  理由(附数量级):单次载荷 <1KB,请求频率是每秒几次量级,延迟至多一个
  轮询间隔——对一盏氛围灯来说完全够用;而且是无状态的,天然自愈(挂件或
  `beacon-serve` 任何一侧重启,下一次轮询就恢复正常,不需要重新握手/重连
  逻辑)。
- **SSE 是一个已记录在案的未来升级方向**(服务端→客户端推送,单向,同样走
  token 鉴权,内建自动重连——之所以选它而不是 WebSocket,是因为 WebSocket
  的双向通道对这个场景是不必要的复杂度)。协议本身(即上面这份 JSON)与
  传输方式无关,所以将来加 SSE 不需要改协议的任何一个字段。

## 挂件:多源消费者

- 配置项 `sources`:一个列表,每一项是 `{ name, url, token, enabled }`
  (同机用 `localhost`,远程主机用你自己配好的地址——可达性本身是你自己
  的 VPN/LAN 问题,不是这个列表要解决的)。`name` 是一个简短的显示标签;
  `enabled`(默认 `true`)可以让你从设置菜单暂停某个 source,而不必删掉它。
- **并发轮询 + 每个 source 独立的短超时**(v2 Phase 2):每一个已启用的
  source 都同时发起请求(而不是一个接一个地轮询),各自配有约 2-3 秒的
  `HttpClient` 超时——这样一个慢/不可达的 source 绝不会拖慢其他 source 的
  结果,也不会让这一轮轮询的耗时超过那一个 source 自己的超时时长。
- 挂件把结果**按 `host` + `sid` 合并**,归纳成横跨所有 source 的同一套 3
  盏灯。
- 单行上下文标签按 host/source 打标签,例如 `🔴 [NUC/claude] …`。
- **单个 source 的降级(per-source degrade)**:某个 source 这一轮失败或
  超时,只贡献 0 个会话(从归纳里被丢弃,绝不会被当成"过期但仍算活的"显
  示出来),不影响其他 source 的会话——这是由超时驱动、按 source 独立判定
  的,不是一个共享/全局的失败状态。
- **单个 source 的启用/禁用**(v2 Phase 2):`enabled: false` 的 source 在
  发出任何请求**之前**就会被过滤掉——对它是零请求,而不是一次快速的空操
  作——通过设置菜单里一个可勾选的"Sources"子菜单实现(每个配置好的 source
  一项,标签取自 `name`);切换会持久化写回 `config.json`,并在下一次轮询
  周期立即生效。可以用来快速暂停一个远程 source(例如离开办公室时的那台
  PC),而不必删掉它的配置。
- 挂件依旧是只读的——从不修剪(prune)任何一个 source 的数据,清理仍然是
  生产者一侧的职责。

## 可达性

可达性——某台机器上的挂件到底能不能路由到另一台机器上的 `beacon-serve`
(Tailscale、其他 VPN、纯 LAN、防火墙/NAT 穿透等)——是 Evan 自己的网络设
置,不是 Beacon 的代码或安装脚本要配置的东西。Beacon 自己的职责止步于:
`beacon-serve` 绑定 `0.0.0.0` 并用 bearer token 鉴权(见上文"beacon-serve"),
挂件轮询你在 `sources` 里配置的任意地址。此处刻意不做进一步展开——见文档
开头的说明。

## GUI 配置(设置菜单)+ 配置文件布局

- 把一批常用开关挪进右键设置菜单:Mode、Tray Style(已有),再加上
  `off_style`(neutral/tinted)、`working_effect`(solid/pulse)、
  `pin_all_desktops`(on/off),以及一个 `background_opacity` 预设子菜单
  (100/75/50/25/0%)。低频的数值型配置项(颜色、计时、阈值)继续只走
  JSON,不进菜单。
- 配置文件:把 `_options` 这个注释性说明块挪到文件**末尾**——它是参考
  资料,不应该占据文件开头的位置。

## 阶段进展

不再用"Phase N"编号——多主机、多 agent 工具的目标架构本身已经完整落地
(下面两条),往后是一份开放的"未来候选项"清单,而不是排定顺序的阶段。

- **Phase 1 ✓**(本机 / local):`beacon-serve`(轮询)+ adapter 写本机本地
  目录 + 挂件的 `sources`(HTTP)——验证了 PC-WSL → PC-Host(localhost)这
  条路径。实现细节见 [`serve.md`](serve.md)、
  [`event-schema.md`](event-schema.md)的 `source`/`host` 一节、
  [`config.md`](config.md)的 `sources` 一节。
- **Phase 2 ✓**(多主机 / multi-host,**含这一轮 wrap-up**):远程可观测的
  就绪——已安装的 `beacon-serve` 绑定 `0.0.0.0`(bearer token 作为唯一的
  安全边界,见上文"beacon-serve"),不再仅回环;挂件的多源消费者获得了并
  发轮询 + 每 source 独立短超时、由超时驱动的 per-source 降级,以及一个
  per-source 启用/禁用开关(设置菜单的"Sources"子菜单)——见上文
  "beacon-serve"、"挂件:多源消费者"。**这一轮 wrap-up 补上了让"多主机"真正
  可操作的那一半**:`adapters/` 按工具分层(见上文"`adapters/` 分层")、
  安装脚本拆分为 `install-serve.sh` + `install-adapter.sh <tool>`(见
  [`install.md`](install.md)),以及一份从零部署到自检的 AI 可执行手册
  ([`deploy-runbook.md`](deploy-runbook.md))——任何一台新的 Linux 主机
  (WSL、笔记本、无头 NUC……不再区分"哪种主机是特殊情况")都走同一条通用
  部署路径,不需要为"NUC"这类特定主机类型单独规划一个阶段。真正搭建跨主机
  可达性(Tailscale 或任何其他 VPN/LAN)仍然是 Evan 自己的独立步骤,不属于
  本文范围——见上文"可达性",以及 `deploy-runbook.md`"可达性:提醒人类去
  做"一节里更具体的、按拓扑给出的提示。
- **未来候选项**(没有排定顺序,谁先做取决于实际需要):
  - **同一个挂件里混用本地 + HTTP source**(给每个 source 加一个
    `type: file|http`,让一个挂件既能读本地 sessions 目录、又能同时轮询远程
    的 `beacon-serve` source)。**目前不支持**——今天严格是二选一:
    `sources: []` 是 file 模式(只读本地目录),非空 `sources` 是 HTTP 模式
    (只轮询),由列表是否为空决定,`SourceConfig` 只有
    `{Name, Url, Token, Enabled}`、没有 per-source 的类型字段(见
    `windows/beacon-widget/MainWindow.cs` 的 `PollAsync` 和
    [`config.md`](config.md)"`sources` 是模式开关")。**仅记录为未来候选项,
    不是已排期的工作。**
  - **SSE 传输**替代轮询(见上文"beacon-serve"里的设计备注,协议本身不变)。
  - 更多 agent 工具的 adapter(`reasonix`、`mimo`、`opencode`……)——照着
    [`adapters/TEMPLATE.md`](../adapters/TEMPLATE.md)写。
  - 一个飞书(Feishu)消费端(`beacon-serve` 的另一种消费者,和挂件平行,
    不需要改协议)。
  - 一盏硬件信号灯(把三色状态映射到一个物理指示灯,而不只是 Windows 上的
    软件挂件)。
