# 配置项参考

> English: [English version](config.en.md)

一份纯 JSON 文件,所有配置项都是可选的(每个键都有硬编码的默认值,所以
文件缺失或只填了一部分都不会出问题)。这个文件实际上是 JSONC——挂件的
加载器同时容忍 `//` 行内注释和尾随逗号(`JsonDocumentOptions` 配合
`CommentHandling.Skip` + `AllowTrailingCommas`),所以你可以在编辑数值的
同时保留说明性注释。

默认位置:`%USERPROFILE%\.beacon\config.json`(从 WSL 访问即
`/mnt/c/Users/<user>/.beacon/config.json`)。设计上是自解释的——首次运行
的挂件(尚不存在 `config.json`)会自动把下面这份带完整注释的模板写到该
路径,所以每个配置项及其作用无需查阅本文档、直接在文件里就能看到。本仓库
在 [`beacon.config.example.json`](../beacon.config.example.json) 中提供了
同样的内容——两者都由同一个源头 `BeaconConfig.ConfigTemplateJson` 生成,
因此不会产生偏差。如果你不想等首次运行,可以自己把示例文件复制过去(再
编辑),或者使用设置菜单里的"Open config…"(效果与首次运行时的写入相同)。

注意:这份 JSONC 格式化只能保持到挂件自身的读-改-写流程
(`BeaconConfig.MutateConfigFile`,被 Mode / Tray Style / Size 设置菜单项以及
"记住浮窗挂件拖动位置"这个功能使用)下一次改动该文件为止——`JsonObject`
的重新序列化不会保留注释,所以全新安装之后第一次拖动窗口或切换
Mode/Tray Style/Size,都会把 `config.json` 重写成纯粹的、不带注释的 JSON。数值
会被精确保留;只有说明性注释会在那一刻丢失。删除 `config.json` 并重新
启动(或者删除后使用"Open config…"),即可重新拿到带完整注释的模板。

## `sources` 是模式开关(file 模式 vs HTTP 模式)

`sources` 不只是又一个普通字段——它是挂件**两种工作模式之间的显式开关**,
由这个列表**是否为空**决定,严格二选一:

- **`sources: []`(空,默认)→ file 模式。** 挂件直接读本地的 sessions 目录
  (`%USERPROFILE%\.beacon\sessions`),不走 HTTP、不用 token、不需要
  `beacon-serve`。这是最简单的单机部署。
- **`sources: [ {url, token, …}, … ]`(非空)→ HTTP 模式。** 挂件不再读本地
  目录,改为通过 HTTP 轮询每一个配置好的 source(`GET {url}/sessions`,bearer
  token),用于查看一台或多台主机(包括远程主机)。每个 source 需要对应一个
  `beacon-serve`。

**没有 per-source 的"本地 vs http"类型**——今天就是整体二选一(见
[`architecture-v2.md`](architecture-v2.md)"未来候选项")。两种模式各自的从零
部署顺序见 [`deploy-runbook.md`](deploy-runbook.md)。下面这行 `sources` 表格项
是该字段本身的逐项语义。

| 配置项 | 默认值 | 含义 |
|-----|---------|---------|
| `_options` | *(仅供参考)* | 一个仅用于文档说明的字段,列出字符串枚举类配置项(`mode`、`tray_style`、`language`、`off_style`、`working_effect`、`toast`)各自允许的取值。加载器会忽略它,并且**在挂件重写配置文件时予以保留**,所以这些可选值会一直显示在你的 `config.json` 里 |
| `poll_interval_ms` | `1500` | 挂件重新扫描 sessions 目录的间隔 |
| `blink_interval_ms` | `500` | 一盏闪烁的灯 开/关 切换的周期 |
| `debounce_ms` | `1200` | 一个原始灯值在被显示出来之前,必须保持不变的最短时间 |
| `dock_corner` | `"top-right"` | `top-right` \| `top-left` \| `bottom-right` \| `bottom-left`——首次运行时的默认停靠位置,距屏幕边缘约 36px 边距。只在挂件第一次被拖动之前生效;之后由 `window_x`/`window_y`(见下文)接管 |
| `stale_minutes` | `15` | 一个会话多久没有更新之后,就不再计入任何灯的统计。**不适用于 `working` 会话**——见下面 `working_max_minutes`(见 [`lamp-semantics.md`](lamp-semantics.md)"状态感知的过期")。serve 模式下,进程仍存活且在等具体答复的会话也不适用 |
| `drop_minutes` | `20` | 一个会话多久没有更新之后,其文件会被删除。**不适用于 `working` 会话**——见下面 `working_max_minutes`。serve 模式下,进程仍存活的会话不会消失;HTTP 来源只从挂件里过滤,不删文件 |
| `working_max_minutes` | `720` | 仅针对 `working` 会话的独立安全上限(单位分钟):`working` 会话的真正终点是 hook 的 `Stop` 事件,而不是超时,所以它完全不用上面两个短 cutoff,而是等这么多分钟没有更新之后才不再计入灯的统计 / 删除文件——足够宽松,一次真实的长任务不会被误判,只有 hook 真的崩溃(`Stop` 从未触发)才会最终被清理。`0` = 永不过期(`working` 会话的文件永远不会因为过期被删除)。见 [`lamp-semantics.md`](lamp-semantics.md)"状态感知的过期" |
| `done_blink_seconds` | `6` | 一个会话进入 `bg_done` 状态时,黄灯闪烁多久之后转为常亮(常亮会一直持续,直到该会话离开 `bg_done` 或过期) |
| `mode` | `"both"` | `floating` \| `tray` \| `both`——哪些呈现方式渲染(见 [`lamp-semantics.md`](lamp-semantics.md)"呈现方式:浮窗 / 托盘 / 双模式")。可从设置菜单实时切换 |
| `tray_style` | `"combined"` | `combined` \| `separate`——一个迷你三色灯托盘图标,或者 3 个独立的全尺寸单灯托盘图标(见 [`lamp-semantics.md`](lamp-semantics.md)"托盘样式:combined / separate")。仅在 `mode` 为 `tray` 或 `both` 时有意义。可从设置菜单的 Tray Style 子菜单实时切换 |
| `language` | `"auto"` | `auto` \| `zh` \| `en`——菜单、队列、悬停提示和灯语说明的语言,`auto` 跟随 Windows 显示语言。可在设置菜单里实时切换。hook 弹出的 toast 仍为英文 |
| `working_effect` | `"solid"` | `solid` \| `pulse`——绿灯在**浮窗挂件**上点亮时的呈现方式(纯色,或缓慢的呼吸式渐隐渐显);托盘图标里的迷你灯无论如何都始终以纯色显示绿灯 |
| `background_opacity` | `1.0` | 外壳 `Border` **仅背景**的 alpha 值,限制在 `0.0`–`1.0`(见 [`lamp-semantics.md`](lamp-semantics.md)"背景透明度")。`0` = 完全透明的底板(只看到边框 + 实心灯),`1` = 不透明底板。三个灯珠无论这个值是多少都始终保持完全不透明。可通过"Reload config"实时切换。取代了旧的 `transparent` 布尔值和作用于整个窗口的 `opacity` 配置项(两者均已移除——已有配置文件里遗留的 `transparent: true` 依然会被当作兼容回退读取,映射为 `background_opacity: 0`) |
| `border_thickness` | `2.0` | 外壳 `Border` 的边框粗细,单位 DIP;`0` = 无边框。即便在 `background_opacity: 0` 时也会渲染(见 [`lamp-semantics.md`](lamp-semantics.md)"外壳边框")。可通过"Reload config"实时切换 |
| `border_color` | `"#33383F"` | 外壳 `Border` 的边框颜色(十六进制)。可通过"Reload config"实时切换 |
| `off_style` | `"tinted"` | `neutral` \| `tinted`——灭灯要么显示为纯色的 `colors.off`,要么显示为该灯自身点亮色的加深版本(见 [`lamp-semantics.md`](lamp-semantics.md)"灭灯样式")。可通过"Reload config"实时切换 |
| `scale` | `1.0` | 浮窗挂件的尺寸倍数,限制在 `1.0`–`10.0`(NaN/Infinity 之类的值回退为 `1.0`)。**只作用于浮窗挂件**——每盏灯、灯间距、内边距和边框的 DIP 会一起等比放大;托盘图标的尺寸由 Windows 决定,完全不受影响(见 [`lamp-semantics.md`](lamp-semantics.md)"挂件尺寸(scale)")。可从设置菜单的 **Size** 子菜单实时切换,该子菜单提供 `1x` / `2x` / `5x` / `10x` 四个预设,并把你的选择持久化写回这里。手动编辑时,范围内的任意其他值(例如 `3.5`)同样有效——此时 Size 子菜单会在预设下面多显示一项 `3.5x (custom)` 并勾选它,因此子菜单永远恰好有一个勾、且落在真正生效的值上(点这一项是空操作——它本就是当前值)。"Reload config"也会重新应用它 |
| `queue_width` | `440` | 单击挂件弹出的会话面板的宽度,限制在 `260`–`800`。可从设置菜单的 **Panel width** 子菜单选择 `300` / `340` / `380` / `440`,选择会写回这里 |
| `pin_all_desktops` | `true` | 为 `true` 时,浮窗挂件会被固定,跟随你切换到 Windows 的每一个虚拟桌面,而不是只显示在它被创建时所在的那一个(见 [`lamp-semantics.md`](lamp-semantics.md)"固定到所有虚拟桌面")。尽力而为——即便失败也绝不会阻塞启动或让挂件崩溃。只在启动时应用一次,无法通过"Reload config"实时切换(需要修改后重新启动) |
| `toast` | `"red"` | `red` \| `all` \| `off`——由**hook**读取,而非挂件(见 [`event-schema.md`](event-schema.md)"Toast 通知(hook 的副作用)") |
| `sources` | `[]` | 一个 `{ "name", "url", "token", "enabled" }` 列表,轮询 `GET {url}/sessions`(带 `Authorization: Bearer <token>`),取代直接读取本地 sessions 目录。空数组(默认)= 本地目录模式,与 v1 完全一致——仍然被支持的兜底路径。非空 = **并发**轮询每一个**已启用**的 source(各自带独立的短超时,v2 Phase 2),按 `host`+`sid` 合并全部会话,并按 host/source 给上下文标签打标签。`name` 是设置菜单 Sources 子菜单里的显示标签(省略时回退为 `url`)。`enabled`(默认 `true`,v2 Phase 2)可以从该子菜单暂停某个 source(例如离开办公室时的那台 PC)而不必删掉它的配置——被禁用的 source 完全不会被轮询(零请求),实时切换,持久化写回 `config.json`。某个 source 这一轮失败/超时,只贡献 0 个会话,不影响其他 source(绝不会把过期数据当成活的显示)。见 [`serve.md`](serve.md)(如何跑 `beacon-serve`)、[`architecture-v2.md`](architecture-v2.md)"挂件:多源消费者" |
| `window_x` / `window_y` | 未设置 | 浮窗挂件最后一次被拖动到的屏幕位置。不建议手动编辑——挂件会在拖动结束时自己写入(见下文"窗口位置"),下次启动时再读回来。未设置时(默认状态,例如全新安装)表示"改用 `dock_corner`" |
| `green_pulse_on_update` | `true` | 会话保持 `working`(绿灯已常亮)但其记录 `ts` 在两次轮询之间前进时,绿灯短促脉冲约 3 次再恢复常亮(见 [`lamp-semantics.md`](lamp-semantics.md)"灯效增强(v2 polish)"→"绿灯确认脉冲")。只在浮窗挂件上渲染。可通过"Reload config"实时切换 |
| `entry_pulse` | `true` | 某盏灯的已提交效果从灭变为点亮时给一次简短脉冲;红/黄灯本来就有自己的入场闪烁,实际主要体现在绿灯首次点亮时(见 [`lamp-semantics.md`](lamp-semantics.md)"入场脉冲")。只在浮窗挂件上渲染。可通过"Reload config"实时切换 |
| `red_escalate_minutes` | `5` | 一个在等具体答复(权限、提问、决策)的会话无人理会超过这么多分钟后,闪烁升级一级(更亮,`BeaconConfig.Brighten`)——只升级这一级,不会持续加码。`0` = 关闭。基准是挂件自己的"首次看到该会话处于紧急状态"时钟,而不是记录的 `ts`(见 [`lamp-semantics.md`](lamp-semantics.md)"红灯升级"了解原因)。同时应用于浮窗挂件和两种托盘样式。可通过"Reload config"实时切换 |
| `idle_heartbeat` | `true` | 三盏灯全部处于灭状态时,在三个灯珠上叠加一个非常轻微、缓慢的"存活"呼吸效果,用来分辨"挂件还活着只是没有会话"与"挂件已经卡死/崩溃"(见 [`lamp-semantics.md`](lamp-semantics.md)"空闲心跳")。只在浮窗挂件上渲染——托盘的重绘模型没有持续动画机制。只有当 `border_health_enabled` 判定**至少有一个 source 健康**时(见下文)才会播放——所有 source 都不可达的挂件绝不会显示这个"一切平静"的安心脉冲。可通过"Reload config"实时切换 |
| `border_health_enabled` | `true` | 外壳边框可达性通道的总开关(见 [`lamp-semantics.md`](lamp-semantics.md)"挂件边框健康度")。为 `false` 时,边框始终显示 `border_color` 的朴素外观,与 source 健康度无关,`idle_heartbeat` 也回退到它旧有的"三盏灯全灭就播放"触发条件,不再受 source 健康度约束——完全退回到这个功能出现之前的行为。可通过"Reload config"实时切换 |
| `border_health_debounce_failures` | `3` | 判定某个 source"宕机"之前所需的**连续**轮询失败次数(去抖动,单次抖动绝不会翻转边框)。恢复永远是立即生效——下一次轮询一旦成功就立刻清除宕机状态,与这个值无关。会被限制在 `>=1` |
| `border_degraded_color` | `"#5B7A99"` | 至少一个已启用 source 宕机、但至少还有一个正常时(`Degraded`)的边框颜色——边框会在 `border_color` 和这个十六进制值之间脉动。刻意选用中性的石板蓝,而非红/黄色调,这样绝不会被误认成红(`waiting`)或黄(`bg_done`)灯 |
| `border_blackout_color` | `"#C9CDD3"` | 所有已启用 source 全部宕机时(`Blackout`)的边框颜色——边框会在一个近黑的中性色调和这个十六进制值之间脉动,频率比 degraded 更快。同样刻意选用中性的浅灰/银色调,而非红/黄色调,理由与上面一致 |
| `colors.red` | `"#E74C3C"` | 红灯的十六进制颜色(`waiting` 时点亮) |
| `colors.amber` | `"#F39C12"` | 黄灯的十六进制颜色(`bg_done` 时点亮) |
| `colors.green` | `"#2ECC71"` | 绿灯的十六进制颜色(`working` 时点亮) |
| `colors.off` | `"#3A3A3A"` | 任意灯处于灭状态时的十六进制颜色 |

`colors.*` 这几个配置项是按它们所绘制的物理灯命名的,而不是按点亮它的
会话状态命名——完整的 状态→灯 映射见 [`lamp-semantics.md`](lamp-semantics.md)
"三盏灯"一节。

颜色/计时相关的配置项没有设置界面,这是有意为之——直接编辑 JSON 文件
(或者使用设置菜单的"Open config…"快捷方式)。`mode`、`tray_style`、
`scale`、`queue_width` 和 `language` 有专门的实时 UI 控件(设置菜单的 Mode / Tray Style / Size / Panel width / Language 子菜单);
这里其余的渲染相关配置项(`background_opacity`、
`border_thickness`/`border_color`、`off_style`、……)则通过设置菜单的
"Reload config"实时生效,因为切换这四项足够常见,值得各自单开
一个子菜单。`window_x`/`window_y` 是唯二两个例外——挂件完全通过拖动来自行
管理它们(见下文"窗口位置")。

## 窗口位置

浮窗挂件会记住你上一次把它拖到哪里;不移动的单击打开[注意力队列](attention-queue.md)。在拖动结束时(松开鼠标),它会把当前
的 `Left`/`Top` 写回 `config.json`,存为 `window_x`/`window_y`(与 `mode`
所用的"读-改-写、保留其他键"模式相同——见
`BeaconConfig.SaveWindowPosition`)。下次启动时(或者浮窗窗口被重新显示的
任何时刻,例如从设置菜单把 `mode` 切回 `floating`/`both`),它会恢复到那个
精确的位置,而不是重新停靠到 `dock_corner`——并且会被限制在当前主工作区
范围内,这样即便显示器配置发生了变化(拔掉了某个显示器、分辨率变了),之前
保存的位置也不会让挂件永久停留在屏幕之外。

在挂件从未被拖动过之前(全新安装,或者 `config.json` 中不存在
`window_x`/`window_y`),它会回退到 `dock_corner`,并带有一个舒适的默认
边距(见上面的配置表)。
