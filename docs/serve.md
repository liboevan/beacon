# beacon-serve

> English: [English version](serve.en.md)

> **v2 Phase 1/Phase 2 均已实现(`v2-wrapup` 分支,尚未合并/上线)。** 本文
> 档描述 `serve/beacon_serve.py` 这个组件——把某台生产者主机本地的 sessions
> 目录,通过只读 HTTP 暴露出来,供挂件的多 `sources` 消费(见
> [`architecture-v2.md`](architecture-v2.md)"beacon-serve"一节的设计背景,
> [`config.md`](config.md)"sources"一节的挂件侧配置)。安装侧见下方
> "绑定"和 [`install.md`](install.md)"生产者安装"。
>
> 见下方"绑定"一节——**已安装**的服务(`install/install-serve.sh` 生成的
> systemd 单元)默认绑定 `0.0.0.0`(不再仅回环),这样才能通过 LAN 或你自己
> 搭的任何 VPN(例如 Tailscale)访问到——可达性本身是你自己的网络设置,不
> 属于本文档范围(更具体的、按拓扑给出的提示见
> [`deploy-runbook.md`](deploy-runbook.md)"可达性:提醒人类去做")。此时
> token 是唯一的访问控制边界。

## 是什么

一个纯 Python 3 标准库(零依赖)的小型 HTTP 服务。它还可以在第二个只限本机的
listener 上接收本机自己的 hook 事件(见"Ingest")。对消费者它是只读的:读取某台 Beacon
生产者主机上的本地 sessions 目录(hook 写入的每会话 JSON 文件——见
[`event-schema.md`](event-schema.md)),把当前全部记录通过一个端点暴露出来。
在 WSL、原生 Linux、无头 NUC 上都能跑,不需要装任何包。

## 端点

```
GET /sessions
```

返回 200 + 一个 JSON 数组,数组的每一项是 sessions 目录里当前每一个能被正确
解析的 `*.json` 文件内容(进程已不在的记录会被滤掉,确认存活的会加上 `alive`,见"pid 存活性回收器";
其余原样透传,不做字段补全——缺失的 `source`/`host`
等字段由**消费端**去做默认值/推导,见 [`architecture-v2.md`](architecture-v2.md)
"v1 → v2 的兼容性")。任何解析失败的文件(半写入、损坏)在这一次请求里都会
被静默跳过,不会让服务崩溃或让整个响应失败。

其他路径一律 404。

## 鉴权

Bearer token——每个请求都必须带 `Authorization: Bearer <token>`,用
`hmac.compare_digest` 做恒定时间比较,避免时序旁道。缺失、方案不对、或 token
不匹配,一律 401,不泄露任何细节。

**没有免鉴权模式,也没有硬编码的默认 token。** 如果既没有传 `--token` 也没有
设置 `BEACON_SERVE_TOKEN`,启动时会生成一个随机的、仅本次运行有效的 token,
打印到 stderr 一次——不会写入任何文件、不会持久化,下次启动会是另一个 token。

## 绑定

`beacon_serve.py` 自身的裸机/手动运行默认值(完全不传 `--host`)是
`127.0.0.1:7691`(仅本机回环)——手动跑这个脚本时的安全默认值。

**已安装**的服务(`install/install-serve.sh` 生成的 systemd 单元)则
默认绑定 `0.0.0.0:7691`——每一张网卡,而不只是回环——这样才能通过 LAN 或
你自己搭建的任何 VPN(例如 Tailscale)访问到。安装时可通过
`BEACON_SERVE_HOST` 覆盖(例如 `BEACON_SERVE_HOST=127.0.0.1` 让某一次安装
继续保持仅回环)。见 [`install.md`](install.md)"生产者安装"一节。

**安全提示:** 绑定 `0.0.0.0` 会把 `/sessions` 暴露在这台主机的每一张网卡
上,而不只是你选定的那一张——没有 IP 白名单。此时 bearer token(见下文)
是唯一的访问控制边界。这是一个可以接受的取舍,因为(a)每个请求仍然必须
带 token,并以恒定时间比较;(b)暴露出去的数据有限——状态、任务标签、
cwd、会话名、pane 位置,以及两段短文字:最后回复的片段(约 110 字符)和会话在等
什么(`ask`,约 200 字符)。后两者可能引用命令或对话内容。可达性本身——某台远程
挂件到底能不能路由到这台主机的地址——是你自己的网络设置(Tailscale、
VPN、LAN),完全不属于 `beacon-serve` 及其安装脚本的范围。

## 只读

消费者发来的任何请求都不能在 sessions 目录里写入或删除东西:上面这个 listener 只读。
清理由别处负责:engine 的垃圾回收(见 [`event-schema.md`](event-schema.md)"hook 内部记录"),
以及本地目录模式下挂件的 `SessionStore.Load(..., deleteExpired: true)`。

这个服务里唯一的写入方是下面的 ingest listener。它是另一个 listener,只有本机能连到。

## Ingest

第二个 listener 接收本机 Claude Code 自己的事件,这样每个事件不用再启动进程:

```
POST http://127.0.0.1:7692/event/claude      body:hook 的 JSON 输入
```

Claude Code 用 `type: "http"` 的 hook 发送
(`install/install-adapter.sh claude --http` 写入 8 个绑定)。服务用 command hook
跑的同一份代码处理事件:`adapters/claude/translate.py` 和
`adapters/_lib/beacon_adapter_engine.py`,从它旁边的 `adapters/` 目录加载,写出同样的
sid 文件。两条路径连内部记录目录也是同一个,所以一个会话可以从一条换到另一条。

| | command hook(`hook.sh`) | HTTP hook(ingest) |
|---|---|---|
| 每个事件 | 一个 `sh` 加一个 `python3` 进程 | 向常驻进程发一次请求 |
| 实测(机器空闲时) | 约 18 ms | 不到 1 ms |
| 需要本机有 `beacon-serve` | 不需要 | 需要 |
| `beacon-serve` 不在线时 | 不受影响 | 灯不更新,而且 Claude Code 在每个事件上等满 hook 的 timeout(安装值 2 秒) |
| 会话的 pid、名字、pane | 来自 hook 自己的进程祖先和环境变量 | 来自 Claude Code 的 session registry(`~/.claude/sessions/<pid>.json`)和 `/proc/<pid>/environ` |

- **只限本机。** listener 绑定 `127.0.0.1`,这个地址不可配置。`--ingest-port 0`
  (或 `BEACON_SERVE_INGEST_PORT=0`)关闭它;找不到 `adapters/` 目录时也是关闭的。
- **没有 token。** 本用户的任何进程本来就能直接写 sid 文件。本机浏览器里打开的网页
  由三项检查挡住:`Host` 头必须是 `127.0.0.1` 或 `localhost`;`Content-Type` 必须是
  `application/json`(网页跨域发这个类型必须先 preflight,而 `OPTIONS` 不被应答);
  session id 必须是一个普通文件名。
- **真实事件永远不报错。** 格式正确的请求总是得到空的 `200`,不论处理中发生什么;
  失败写进服务的日志。
- **registry 是 Claude Code 自己的格式。** 在里面找不到会话时,记录没有 `pid`、
  `name` 和跳转目标;灯照常工作。
- **toast** 由服务发出(它启动 `powershell.exe`),在单独的线程里。toast 级别最多每
  30 秒从挂件配置重读一次。

## pid 存活性回收器(pid-liveness reaper)

**修的是哪个 bug**:一个 `working` 会话由挂件自己那个宽松的
`working_max_minutes` 安全上限(默认 720 分钟 = 12 小时——见
[`lamp-semantics.md`](lamp-semantics.md)"状态感知的过期")管辖,而不是短
cutoff `stale_minutes`/`drop_minutes`。如果拥有这个会话的 Claude Code 进程被
挂起(例如 `kill -STOP`/Ctrl-Z,proc 状态变成 `T`)或者直接被杀死
(`kill -9`),它根本没有机会触发 `SessionEnd`,于是它的 sid 文件永远不会被
删除,记录就一直停在 `state: "working"`——哪怕什么都没在跑,依然把挂件的
绿灯钉在那里长达 12 小时。

**修法**:`load_sessions()` 在把记录返回给 handler 之前,会先套一层存活性
过滤器。一条记录(不论状态)会**从 `/sessions` 响应里被省略**(绝不会从磁盘上
删除——上文的只读契约不变),条件是以下**全部**满足:

- 记录里带有一个整数类型的 `pid`
- 这台主机有 `/proc`(Linux/WSL——没有 `/proc` 的话 pid 就没有意义)
- 记录的 `host` 与这台服务器自己的 `socket.gethostname()` 一致(pid 只在
  产生它的那台主机上才有意义——来自其他主机的记录,无论 pid 是什么,永远
  不会被回收)

……并且这个 `pid` 被判定为**不存活**:`/proc/<pid>` 不存在(进程已经没了),
或者它的 `/proc/<pid>/stat` 状态是 `Z`/`T`/`t`(僵尸,或已停止/挂起),或者
记录里的 `pid_start` 与该 pid 当前的启动时间不一致(这个 pid 在记录写入之后
被一个不相关的进程复用了)。

通过检查的记录会带上 `"alive": true`(只在响应里,不写磁盘)。挂件据此让会话一直留在
队列里,并让等待具体答复的红灯不过期。

本机的 Claude Code 会话,`name` 还会换成 `~/.claude/sessions/<pid>.json` 里的当前名字(同样只在
响应里;读不到就保留原值),见 [`event-schema.md`](event-schema.md) 的 `name`。这是本服务唯一
了解具体工具的地方。

其余每一种记录——没有 pid 的、来自另一台主机的,或者服务
跑在非 Linux 主机上的——都原样透传,不受任何影响。检查某一条记录时如果出
现任何异常,一律**失败即保留(fail open)**:保留这条记录而不是把它藏起来,
这样一次解析上的小故障绝不会让一个真正活着的、红灯/`waiting` 的会话从挂件
的视野里凭空消失。

生产者一侧:`pid`/`pid_start` 由 `adapters/claude/hook.sh` 写入(只限
Linux/WSL,通过遍历 `/proc` 祖先链找到 owning 的 `claude` 进程——见
[`event-schema.md`](event-schema.md)"pid"/"pid_start"),再由共享引擎的
`write_sid()` 持久化。`hook.ps1`(原生 Windows)目前还没有实现这部分,所以
Windows 产生的记录本来就没有 `pid`,永远不会被回收——安全,行为不变。

**开关**:`$BEACON_SERVE_REAP`(默认开启;`0`/`false`/`off` 关闭回收器,原样
提供磁盘上读到的每一条记录)或 `--no-reap` 命令行参数(等价于把这个环境变量
设为 `off`,作用于整次运行)。实现在 `serve/beacon_serve.py` 的
`_pid_alive`/`reap_dead_sessions`。

## 用法

```bash
# 直接跑(手动验证——见下方"生产 vs. 手动运行")
python3 serve/beacon_serve.py --sessions-dir ~/.beacon/sessions --host 127.0.0.1 --port 7691 --token <token>

# 或者用薄封装脚本(等价,额外做了 python3 解释器解析)
./serve/run-beacon-serve.sh --sessions-dir ~/.beacon/sessions --token <token>

# 查看全部选项(包括 --ingest-port、--adapters-dir、--state-dir)
python3 serve/beacon_serve.py --help
```

### 生产 vs. 手动运行

上面这几条命令是**直接从这个 git 仓库**跑的——适合手动验证,但如果你打算
让 `beacon-serve` 长期跑着,不要直接从仓库里启动它:源码 == 运行时意味着
一次 `git pull`/`checkout`/切换 worktree 会改动一个正在运行的服务所依赖的
文件。见 [`install.md`](install.md)"生产者安装"一节的
`install/install-serve.sh`——它把 `beacon_serve.py` 拷贝到一个稳定的
`$BEACON_HOME/bin/` 安装目录,生成 token(`$BEACON_HOME/token`),并写出一个
systemd 用户单元(`ExecStart` 直接带上 `--sessions-dir`/`--token-file` 参数
运行安装好的拷贝——token 由 `beacon_serve.py` 自己在启动时从
`$BEACON_HOME/token` 读取,没有派生的 `EnvironmentFile`)。实际启用该
systemd 服务(`systemctl --user enable --now beacon-serve`)是安装脚本之外
一个需要 Evan 明确批准的独立"上线"步骤。

| 参数 | 环境变量 | 默认值 | 含义 |
|------|----------|--------|------|
| `--sessions-dir` | `BEACON_SERVE_SESSIONS_DIR` | `~/.beacon/sessions` | 要读取的本地 sessions 目录——与 hook 的 `BEACON_LOCAL_SESSIONS_DIR` 默认值刻意保持一致,见 [`event-schema.md`](event-schema.md) |
| `--host` | `BEACON_SERVE_HOST` | `127.0.0.1` | 绑定地址——这是这个参数/模块自身的默认值(裸机手动运行时)。**已安装**的 systemd 服务在安装时把它覆盖为 `0.0.0.0`(见上文"绑定"、[`install.md`](install.md)"生产者安装")——这个覆盖写在生成的 unit 文件的 `ExecStart` 里,不是这个模块自身默认值的改动 |
| `--port` | `BEACON_SERVE_PORT` | `7691` | 绑定端口 |
| `--token` | `BEACON_SERVE_TOKEN` | *(不设置)* | bearer token,优先级最高 |
| `--token-file` | `BEACON_SERVE_TOKEN_FILE` | `~/.beacon/token` | 从文件读取 bearer token——**唯一权威来源**;`--token`/`$BEACON_SERVE_TOKEN` 若设置则覆盖它。都没有则生成一个随机临时 token 并在启动时打印一次 |
| `--no-reap` | `BEACON_SERVE_REAP`(`0`/`false`/`off`) | 回收器默认开启 | 关闭本次运行的 pid 存活性回收器——原样提供磁盘上读到的每一条记录,包括 owning 进程已经死亡/被挂起的记录,也不再加 `alive`。见上文"pid 存活性回收器" |

命令行参数优先于环境变量;`--token`/`$BEACON_SERVE_TOKEN` 优先于 `--token-file`。

## 挂件侧怎么接

把 `beacon-serve` 启动时打印(或你自己通过 `--token`/`$BEACON_SERVE_TOKEN`
指定)的 token,填进挂件 `config.json` 的 `sources` 数组(见
[`config.md`](config.md)):

```json
"sources": [
  { "url": "http://127.0.0.1:7691", "token": "<粘贴 beacon-serve 打印的 token>" }
]
```

## Phase 1 验证过什么

- 一次干跑的 hook 事件序列(`UserPromptSubmit` → `Notification` → `Stop` →
  `SubagentStart` → `SubagentStop`)写入一个**草稿**本地目录,产出带
  `source`/`host` 字段的记录。
- `beacon-serve` 指向该草稿目录:正确 token 的 `GET /sessions` 返回该记录;
  错误/缺失 token 均被拒绝(401);半写入/损坏文件被静默跳过、服务不崩溃。
- 从 **Windows 一侧**(通过 `powershell.exe` 的 `Invoke-WebRequest`)访问
  `http://127.0.0.1:7691/sessions`——确认 WSL2 的 localhost 端口转发能把 WSL
  里跑的 `beacon-serve` 暴露给 Windows 主机自己(这是本阶段要验证的关键点)。
- 挂件的 `--selftest-http` 模式(见 [`architecture-v2.md`](architecture-v2.md)
  "挂件:多源消费者")针对同一个 `beacon-serve` 实例跑:验证 fetch → merge →
  reduce 整条链路,以及一个不可达/鉴权失败的 source 会被降级(该 source 的
  会话计为 0,不影响其他 source),而不是被当成过期数据继续显示。

以上都是在**草稿目录**里做的(从未使用过真实的 `~/.beacon/sessions`),且
只在 `v2-phase1` 分支上验证——把生产环境的 hook 写入目录、挂件的
`sources` 配置真正切过去,是一个需要 Evan 明确批准的独立上线步骤,不属于本
文档的范围。

## 日志

`beacon-serve` 把日志写到 **stderr**;作为 systemd 用户服务运行时,它们自动进
**journald**——用 `journalctl --user -u beacon-serve` 查看。**不写 `/var/log`**
(那是系统路径,用户服务不该往那写)。为避免刷屏,**成功的轮询(2xx)不记日志**
(widget 每 1–2 秒轮询一次);只记录启动、绑定失败、鉴权失败(401)和 5xx。
