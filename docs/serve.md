# beacon-serve

> English: [English version](serve.en.md)

> **v2 Phase 1/Phase 2 均已实现(`v2-wrapup` 分支,尚未合并/上线)。** 本文
> 档描述 `serve/beacon_serve.py` 这个组件——把某台生产者主机本地的 sessions
> 目录,通过只读 HTTP 暴露出来,供挂件的多 `sources` 消费(见
> [`architecture-v2.md`](architecture-v2.md)"beacon-serve"一节的设计背景,
> [`config.md`](config.md)"sources"一节的挂件侧配置)。这次 2026-07 wrap-up
> 没有改动 `beacon_serve.py` 本身——改动的是安装侧(见下方"绑定"、
> [`install.md`](install.md)"生产者安装")。
>
> 见下方"绑定"一节——**已安装**的服务(`install/install-serve.sh` 生成的
> systemd 单元)默认绑定 `0.0.0.0`(不再仅回环),这样才能通过 LAN 或你自己
> 搭的任何 VPN(例如 Tailscale)访问到——可达性本身是你自己的网络设置,不
> 属于本文档范围(更具体的、按拓扑给出的提示见
> [`deploy-runbook.md`](deploy-runbook.md)"可达性:提醒人类去做")。此时
> token 是唯一的访问控制边界。

## 是什么

一个只读的、纯 Python 3 标准库(零依赖)的小型 HTTP 服务:读取某台 Beacon
生产者主机上的本地 sessions 目录(hook 写入的每会话 JSON 文件——见
[`event-schema.md`](event-schema.md)),把当前全部记录通过一个端点暴露出来。
在 WSL、原生 Linux、无头 NUC 上都能跑,不需要装任何包。

## 端点

```
GET /sessions
```

返回 200 + 一个 JSON 数组,数组的每一项是 sessions 目录里当前每一个能被正确
解析的 `*.json` 文件内容(原样透传,不做字段补全——缺失的 `source`/`host`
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
带 token,并以恒定时间比较;(b)暴露出去的数据本身敏感度很低(每会话的
`working`/`waiting`/`bg_done` 状态、一个任务标签、一个 cwd——不含任何凭证、
代码,或超出简短 last-assistant 片段的消息内容)。可达性本身——某台远程
挂件到底能不能路由到这台主机的地址——是你自己的网络设置(Tailscale、
VPN、LAN),完全不属于 `beacon-serve` 及其安装脚本的范围。

## 只读

这个进程**从不**往 sessions 目录写入或删除任何东西。会话文件的清理
(`drop_minutes` 等价的生命周期管理)始终是生产者一侧的职责——目前这份职责
其实落在挂件的 `SessionStore.Load(..., deleteExpired: true)` 里(本地目录消
费者路径);`beacon-serve` 完全不参与、也不需要参与这件事。

## 用法

```bash
# 直接跑(手动验证——见下方"生产 vs. 手动运行")
python3 serve/beacon_serve.py --sessions-dir ~/.beacon/sessions --host 127.0.0.1 --port 7691 --token <token>

# 或者用薄封装脚本(等价,额外做了 python3 解释器解析)
./serve/run-beacon-serve.sh --sessions-dir ~/.beacon/sessions --token <token>

# 查看全部选项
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
