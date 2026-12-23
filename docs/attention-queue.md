# 注意力队列与跳转

> English: [English version](attention-queue.en.md)

三盏灯回答"有没有会话需要我",队列回答"是哪一个、它在等什么"。左键单击浮窗或
托盘图标打开;再次单击、按 Esc 或点到别处关闭。

## 分组与排序

| 分组 | 包含的会话 | 组内顺序 |
|---|---|---|
| `NEEDS YOU` | `waiting`,且 `reason` 为 `permission` / `question` / `decision` | 等得最久的在前 |
| `FINISHED` | `waiting` / `phase_done`,以及 `bg_done` | 最近结束的在前 |
| `RUNNING` | `working` | 最近开始的在前 |
| `SAFE TO CLOSE` | `idle` | 最近结束的在前 |

中文界面里四组依次为「需要你」「已结束」「进行中」「可以关闭」。

状态从哪里来,见 [`lamp-semantics.md`](lamp-semantics.md)"每会话状态机"。

每一行显示:

- **名称**:`name`(`/rename` 的名字、会话标题或启动时的 `--name`),没有则用 `who`。
- **说明**:等你的行显示问题或权限说明原文;`⏳` 的行显示在等什么;后台任务的行固定
  显示 `Background task running`;其余显示最后一条回复或任务。
- **时长**:进入当前状态多久(`since`)。工具调用不影响它。`hook.ps1`
  的记录没有 `since`,从最近一次更新算起。
- **`›`**:这一行可以跳转。

空心圆点是 `FINISHED`,其余为实心,`SAFE TO CLOSE` 是灰色。

窗口底部的**灯语说明**点开后列出每盏灯和边框的含义;右键菜单里也有入口。

会话何时从队列消失,见 [`lamp-semantics.md`](lamp-semantics.md)"状态感知的过期"。

## 跳转

点击带 `›` 的行,挂件会:

1. 把标题匹配的 Windows Terminal 窗口提到前台。标题都不匹配、且只开了一个窗口时
   用那个窗口;开了多个则不提任何窗口。
2. 运行 `wsl.exe -d <distro> -e bash -lc "exec ~/.beacon/bin/adapters/_lib/focus-pane.sh <session> <pane>"`,
   在 zellij 里切到对应的 tab 和 pane。5 秒超时,超时后重试一次。

### 支持范围

| 环境 | 灯与队列 | 跳转 |
|---|---|---|
| WSL + zellij + Windows Terminal,与挂件同一台机器 | 支持 | 支持 |
| WSL + zellij,其他终端程序 | 支持 | 只切 pane,不会把那个终端的窗口提到前台 |
| tmux,或不用终端复用器 | 支持 | 不支持 |
| 原生 Windows(`hook.ps1`) | 支持,规则较旧 | 不支持 |
| 其他机器上的会话 | 支持 | 不支持 |

跳转还要求:

- 生产者用 `install/install-adapter.sh` 安装过,`focus-pane.sh` 随它装好;`--dev`
  绑定不会安装这个文件。
- WSL 的主机名与 Windows 计算机名相同(WSL 的默认设置)。
- 会话在新版 hook 装好之后至少发过一条消息,pane 信息在那时写入。

### 安全

HTTP 收到的记录按不可信数据处理。命令行是固定的,只填入 distro、session、pane
三个值,每个都必须匹配严格的字符白名单,且记录的 `host` 必须是本机。
`beacon-serve` 仍然只读,不参与跳转。

## 排查

```bash
# 在 WSL 里直接测试切换 pane
~/.beacon/bin/adapters/_lib/focus-pane.sh <session> <pane>; echo $?
```

| 退出码 | 含义 |
|---|---|
| 0 | 已切到 |
| 2 | 参数不合法 |
| 3 | 找不到 pane(已关闭、session 不存在,或 zellij 无法运行) |
| 4 | 切换 tab 或 pane 时 zellij 报错 |
| 5 | 切到了 tab,但没能选中 pane |

`beacon-widget.exe --focus-pane <distro> <session> <pane>` 从 Windows 一侧走同一条
路径,不提窗口。

不直接用 `zellij action focus-pane-id`,是因为 zellij 0.46 从会话外部调用它会返回
0,但已连接的客户端停在原处。

## 实现位置

| 文件 | 职责 |
|---|---|
| `windows/beacon-widget/AttentionQueue.cs` | 分组、排序、行文字(纯函数;`--selftest-queue` 覆盖分组和排序) |
| `windows/beacon-widget/QueueWindow.cs` | 队列窗口 |
| `windows/beacon-widget/PaneJumper.cs` | 校验、提窗口、调用 `wsl.exe` |
| `adapters/_lib/focus-pane.sh` | 在 zellij 里切 tab 和 pane |
