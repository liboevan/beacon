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
(`BeaconConfig.MutateConfigFile`,被 Mode / Tray Style 设置菜单项以及
"记住浮窗挂件拖动位置"这个功能使用)下一次改动该文件为止——`JsonObject`
的重新序列化不会保留注释,所以全新安装之后第一次拖动窗口或切换
Mode/Tray Style,都会把 `config.json` 重写成纯粹的、不带注释的 JSON。数值
会被精确保留;只有说明性注释会在那一刻丢失。删除 `config.json` 并重新
启动(或者删除后使用"Open config…"),即可重新拿到带完整注释的模板。

| 配置项 | 默认值 | 含义 |
|-----|---------|---------|
| `_options` | *(仅供参考)* | 一个仅用于文档说明的字段,列出字符串枚举类配置项(`mode`、`tray_style`、`off_style`、`working_effect`、`toast`)各自允许的取值。加载器会忽略它,并且**在挂件重写配置文件时予以保留**,所以这些可选值会一直显示在你的 `config.json` 里 |
| `poll_interval_ms` | `1500` | 挂件重新扫描 sessions 目录的间隔 |
| `blink_interval_ms` | `500` | 一盏闪烁的灯 开/关 切换的周期 |
| `debounce_ms` | `1200` | 一个原始灯值在被显示出来之前,必须保持不变的最短时间 |
| `dock_corner` | `"top-right"` | `top-right` \| `top-left` \| `bottom-right` \| `bottom-left`——首次运行时的默认停靠位置,距屏幕边缘约 36px 边距。只在挂件第一次被拖动之前生效;之后由 `window_x`/`window_y`(见下文)接管 |
| `stale_minutes` | `15` | 一个会话多久没有更新之后,就不再计入任何灯的统计 |
| `drop_minutes` | `20` | 一个会话多久没有更新之后,其文件会被删除 |
| `done_blink_seconds` | `6` | 一个会话进入 `bg_done` 状态时,黄灯闪烁多久之后转为常亮(常亮会一直持续,直到该会话离开 `bg_done` 或过期) |
| `mode` | `"both"` | `floating` \| `tray` \| `both`——哪些呈现方式渲染(见 [`lamp-semantics.md`](lamp-semantics.md)"呈现方式:浮窗 / 托盘 / 双模式")。可从设置菜单实时切换 |
| `tray_style` | `"combined"` | `combined` \| `separate`——一个迷你三色灯托盘图标,或者 3 个独立的全尺寸单灯托盘图标(见 [`lamp-semantics.md`](lamp-semantics.md)"托盘样式:combined / separate")。仅在 `mode` 为 `tray` 或 `both` 时有意义。可从设置菜单的 Tray Style 子菜单实时切换 |
| `working_effect` | `"solid"` | `solid` \| `pulse`——绿灯在**浮窗挂件**上点亮时的呈现方式(纯色,或缓慢的呼吸式渐隐渐显);托盘图标里的迷你灯无论如何都始终以纯色显示绿灯 |
| `background_opacity` | `1.0` | 外壳 `Border` **仅背景**的 alpha 值,限制在 `0.0`–`1.0`(见 [`lamp-semantics.md`](lamp-semantics.md)"背景透明度")。`0` = 完全透明的底板(只看到边框 + 实心灯),`1` = 不透明底板。三个灯珠无论这个值是多少都始终保持完全不透明。可通过"Reload config"实时切换。取代了旧的 `transparent` 布尔值和作用于整个窗口的 `opacity` 配置项(两者均已移除——已有配置文件里遗留的 `transparent: true` 依然会被当作兼容回退读取,映射为 `background_opacity: 0`) |
| `border_thickness` | `2.0` | 外壳 `Border` 的边框粗细,单位 DIP;`0` = 无边框。即便在 `background_opacity: 0` 时也会渲染(见 [`lamp-semantics.md`](lamp-semantics.md)"外壳边框")。可通过"Reload config"实时切换 |
| `border_color` | `"#33383F"` | 外壳 `Border` 的边框颜色(十六进制)。可通过"Reload config"实时切换 |
| `off_style` | `"tinted"` | `neutral` \| `tinted`——灭灯要么显示为纯色的 `colors.off`,要么显示为该灯自身点亮色的加深版本(见 [`lamp-semantics.md`](lamp-semantics.md)"灭灯样式")。可通过"Reload config"实时切换 |
| `pin_all_desktops` | `true` | 为 `true` 时,浮窗挂件会被固定,跟随你切换到 Windows 的每一个虚拟桌面,而不是只显示在它被创建时所在的那一个(见 [`lamp-semantics.md`](lamp-semantics.md)"固定到所有虚拟桌面")。尽力而为——即便失败也绝不会阻塞启动或让挂件崩溃。只在启动时应用一次,无法通过"Reload config"实时切换(需要修改后重新启动) |
| `toast` | `"red"` | `red` \| `all` \| `off`——由**hook**读取,而非挂件(见 [`event-schema.md`](event-schema.md)"Toast 通知(hook 的副作用)") |
| `window_x` / `window_y` | 未设置 | 浮窗挂件最后一次被拖动到的屏幕位置。不建议手动编辑——挂件会在拖动结束时自己写入(见下文"窗口位置"),下次启动时再读回来。未设置时(默认状态,例如全新安装)表示"改用 `dock_corner`" |
| `colors.red` | `"#E74C3C"` | 红灯的十六进制颜色(`waiting` 时点亮) |
| `colors.amber` | `"#F39C12"` | 黄灯的十六进制颜色(`bg_done` 时点亮) |
| `colors.green` | `"#2ECC71"` | 绿灯的十六进制颜色(`working` 时点亮) |
| `colors.off` | `"#3A3A3A"` | 任意灯处于灭状态时的十六进制颜色 |

`colors.*` 这几个配置项是按它们所绘制的物理灯命名的,而不是按点亮它的
会话状态命名——完整的 状态→灯 映射见 [`lamp-semantics.md`](lamp-semantics.md)
"三盏灯"一节。

颜色/计时相关的配置项没有设置界面,这是有意为之——直接编辑 JSON 文件
(或者使用设置菜单的"Open config…"快捷方式)。`mode` 有专门的实时 UI 控件
(设置菜单的 Mode 子菜单);这里其余的渲染相关配置项(`background_opacity`、
`border_thickness`/`border_color`、`off_style`、……)则通过设置菜单的
"Reload config"实时生效,因为单独切换 `mode` 这件事足够常见,值得为它单开
一个子菜单。`window_x`/`window_y` 是唯二两个例外——挂件完全通过拖动来自行
管理它们(见下文"窗口位置")。

## 窗口位置

浮窗挂件会记住你上一次把它拖到哪里。在拖动结束时(松开鼠标),它会把当前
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
</content>
