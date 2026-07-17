# 三色灯语义

> English: [English version](lamp-semantics.en.md)

本文是 Beacon 三色灯模型的权威规范——既包括 hook 端的每会话状态机,也包括
挂件如何把这些状态渲染出来。如果本文与代码
(`hook/beacon-hook.sh`、`hook/beacon-hook.ps1`、
`windows/beacon-widget/LampReducer.cs`、`windows/beacon-widget/MainWindow.cs`、
`windows/beacon-widget/TrayIcon.cs`)有分歧,说明其中一个错了——两边都要修。
另见 [`event-schema.md`](event-schema.md)了解这些状态被写入的每会话 JSON
契约的确切格式,[`config.md`](config.md)了解每一个挂件/hook 配置项,以及仓库
根目录的 [`README.md`](../README.md)了解项目整体概览。

## 三盏灯

三盏灯始终同时存在,各自独立处于 **灭 / 常亮 / 闪烁** 三态之一,按交通灯
固定顺序从左到右排列:**红、黄、绿**。这个物理顺序和每盏灯自身的颜色永远
不变。会变的是 *哪个会话状态* 点亮哪盏灯:

| 灯 | 会话状态 | 含义 |
|------|---------------|---------|
| 🔴 红 | `waiting` | 需要你——回合已结束且没有任何任务在跑,或触发了权限/输入提示 |
| 🟡 黄 | `bg_done` | 后台完成——在你已经不再盯着这个回合之后,最后一个子任务刚刚完成 |
| 🟢 绿 | `working` | 忙碌中——主回合正在进行,或仍有子任务在跑 |

`waiting` → 红,`bg_done` → 黄,`working` → 绿。这三个字符串就是 hook 写入
的确切 `state` 取值,也是挂件的 `LampReducer` 唯一能识别的值——**hook 和
挂件必须在这几个字面字符串上保持一致**,这份一致性正是两个部件之间的全部
契约。状态名本身与灯的颜色是独立的两件事——`BeaconConfig` 的 `colors.*`
配置项是按它所绘制的那盏灯命名的(`red`/`amber`/`green`/`off`),而不是按点亮它
的状态命名,详见下文"挂件渲染"一节以及 [`config.md`](config.md)中的配置项
参考。

## 每会话状态机(hook 端)

hook(`hook/beacon-hook.sh` 以及行为完全一致的 `hook/beacon-hook.ps1`)会
按主会话(以 `session_id` 为键)维护两项内部记录——从不直接暴露给挂件,仅
用于决定该写入什么样的 `state`:

- **`main_turn`**:`UserPromptSubmit` 之后为 `"working"`,`Stop` 之后为
  `"ended"`。
- **活跃子任务计数**:`SubagentStart` 会新增一条记录(以 `agent_id` 为键),
  `SubagentStop` 会移除对应记录。计数即该集合的大小。

sid 文件的 `state` 字段永远精确地是 `working` / `waiting` / `bg_done` 三者
之一,由下表决定:

| 事件 | 新 `state` | 说明 |
|-------|-------------|-------|
| `UserPromptSubmit` | `working` | 始终如此——清除任何之前的 `waiting`/`bg_done`。同时把 `main_turn` 设为 `working`。 |
| `Stop` | 若活跃子任务计数 > 0 则为 `working`,否则为 `waiting` | 先把 `main_turn` 设为 `ended`,再根据(此刻最新的)计数做判断。 |
| `Notification` | 若 sid 文件当前 `state` 已是 `bg_done`,则保持不变;否则若 `main_turn == working` 则为 `waiting`(**无论**活跃子任务计数是多少);否则(`main_turn == ended`)若活跃子任务计数 > 0 则为 `working`,否则为 `waiting` | `bg_done` 这道防线排在最前:一次空闲的"等待输入"通知绝不能把一个后台完成信号打回红灯(详见下文"`bg_done` 在空闲通知面前保持不变")。其次是 `main_turn == working` 判断:真正的回合中输入/权限请求永远显示红灯,哪怕此时恰好有个后台子任务在跑——用户需要关注的不是那个子任务。只有当 `main_turn == ended`(回合已经结束之后才触发的空闲"等待输入"提醒,不是真正的回合中请求)时,计数才起作用,这与 `Stop` 自身的判断逻辑一致——此时若还有子任务在跑,说明工作仍在进行(绿灯),而不是假的"需要你"(红灯)。该事件**不会**修改 `main_turn`/计数,只是读取它们。 |
| `SubagentStart` | `working` | 计数加一;无论 `main_turn` 是什么,状态都是 `working`。 |
| `SubagentStop` | 若计数归零**且** `main_turn == ended` 则为 `bg_done`,否则为 `working` | 先把计数减一,再做判断。目前 `exit_reason == "error"` 与正常完成一视同仁(同样写 `bg_done`)——详见下文"未来可能的增强"。 |

除 `Notification` 之外,以上规则仍可归纳为同一条基于"或"的稳态规则:

- **`working`**(绿)——当 `main_turn == working` 或活跃计数 > 0。
- **`waiting`**(红)——当 `main_turn == ended` 且计数为 0——轮到你回应了。
- **`bg_done`**(黄)——恰好在*最后一个*子任务完成(`SubagentStop` 把计数
  归零)且此时 `main_turn == ended` 的那一刻——即一次后台完成。会一直保持
  这个状态,直到下一次 `UserPromptSubmit`(→ `working`)或该会话过期(挂件
  侧的截止判断,见下文)——期间触发的空闲 `Notification` **不会**清除它
  (详见下文"黄灯在新提示词出现或过期之前一直保持")。

**`Notification` 是这条"或"规则唯一的刻意例外**——它并不是简单地从上面的
稳态规则重新推导出 `working`/`waiting`,而是套用自己的优先级顺序:

1. 若该会话已经是 `bg_done`,保持不变(详见下文"`bg_done` 在空闲通知面前
   保持不变")——绝不会落入下面任一分支。
2. 否则若 `main_turn == working`,写入 `waiting`——**即便**按上面的稳态
   规则本应得到 `working`(此时活跃计数完全可能 > 0)。这是刻意的覆盖:一次
   真正的回合中输入/权限请求永远显示红灯,因为此刻主回合本身正卡在等用户
   响应,无论后台子任务当下在做什么都不影响这一点。
3. 否则(`main_turn == ended`)回退到稳态规则本身的计数判断:若活跃计数 > 0
   则为 `working`(还有子任务在跑,说明这只是一次空闲提醒而非真正的请求,
   工作也还没完成),否则为 `waiting`(确实空闲、什么都没在跑、轮到你了)。

**优先级说明**:"后台完成之后 `bg_done` 会盖过 `waiting`"并不是一条需要
单独实现的规则——它是事件顺序自然产生的结果。一次计数已经为 0 的 `Stop`
会写入 `waiting`;如果这时一个仍在收尾的子任务随后完成、耗尽了最后一个活跃
名额,那次 `SubagentStop` 会写入 `bg_done`,覆盖掉片刻之前写下的 `waiting`。

## 效果呈现(挂件端)

`windows/beacon-widget/LampReducer.cs` 会把每个会话文件的 `state`(加上配置)
归纳成每盏灯一个 `LampEffect`(`Off` / `Solid` / `Blink`)。三盏灯**始终同时
存在**——没有按会话列出的行,也没有计数——每盏灯只回答"当前是否有 ≥1 个
会话处于这个状态",在每次轮询时对 sessions 目录下的每个 `*.json` 文件做一次
归纳。多个会话/多种状态可以自然共存。

| 灯 | 灭 | 常亮 | 闪烁 |
|------|-----|-------|-------|
| 红 | 没有会话处于 `waiting` | — | ≥1 个会话处于 `waiting`(这就是召唤信号) |
| 黄 | 没有会话处于 `bg_done`(或唯一处于 `bg_done` 的会话已经过期) | ≥1 个 `bg_done` 会话已经过了短暂的闪烁窗口,从此之后一直保持常亮 | 某个 `bg_done` 会话进入该状态的时间在 `done_blink_seconds` 之内 |
| 绿 | 没有会话处于 `working` | ≥1 个会话处于 `working`——纯色显示(`working_effect: "solid"`,默认)或呼吸式渐隐渐显(`working_effect: "pulse"`) | — |

`working_effect: "pulse"` 只是浮窗挂件自身的渲染选项(上表中灯的 灭/常亮
*状态*本身不受影响)。托盘图标里的迷你灯无论 `working_effect` 是什么,绿灯
永远以纯色 常亮/灭 呈现——在那么小的托盘图标尺寸上做动画,重绘开销并不
划算。

- **红灯随输入清除**:一旦你响应了,下一次 `UserPromptSubmit` 就会写入
  `working`,该会话在挂件下一次轮询时就会退出红灯的统计范围。
- **黄灯在新提示词出现或过期之前一直保持**:没有基于挂钟时间的自动衰减。
  一个 `bg_done` 会话会一直保持常亮,直到它要么离开 `bg_done`(一次新的
  `UserPromptSubmit` 把它翻回 `working`),要么过期(`stale_minutes`,不再
  计入任何灯的统计),要么被丢弃(`drop_minutes`,文件被删除)。因此,一次
  你不在场时的完成事件永远不会悄无声息地消失。特别值得一提的是,这也包括
  Claude Code 自身那条空闲的"等待输入" `Notification`,它大约在回合真正
  空闲 60 秒左右触发——如果没有 hook 里"检查当前状态是否已是 `bg_done`"
  这道防线(见上文状态转换表),那条通知会在后台完成之后悄悄把黄灯打回红灯;
  现在 hook 在这种情况下会保持 sid 文件不变。
- **子任务运行期间保持绿灯**:`SubagentStart` 无论主回合是否已经结束,都
  会产生 `working`——所以哪怕你已经不再盯着,一个仍在后台运行的子任务也会
  让绿灯保持点亮,而不是黄灯,直到它真正完成为止。
- **后台完成点亮黄灯**:当*最后一个*仍在运行的子任务完成、而此时主回合
  已经结束,该会话会直接切换为 `bg_done`(黄)——也就是"我离开的时候它
  完成了"这个信号。

**单行上下文标签**:显示优先级最高的触发会话的 `who — task`(状态优先级
为 `waiting` > `bg_done` > `working`,即 红 > 黄 > 绿),这样被召唤时你就
知道该去哪个终端,例如 `nikita #a1b2 — traffic-light widget`。截断到约 60
个字符。无任何活跃会话时为空(`Beacon — idle`)。浮窗挂件默认只显示三盏灯——
没有内嵌文字,保持紧凑——把这行标签作为悬停提示(tooltip)展示,而不是常驻
标签。

**防抖**:每盏灯*显示*的效果只有在新计算出的值连续保持为最新观测值达到
`debounce_ms` 之后才会更新——一次快速的原始值翻转(例如两次轮询恰好碰上
hook 的读-合并-写过程)不会让灯出现可见的闪烁。

**单实例**:一个命名的 OS 互斥体(`Global\BeaconWidgetSingleInstance`)在
启动时把关——在已有一个 `beacon-widget.exe` 运行的情况下再启动第二个,会
立即退出(退出码 0),而不会另起一个重复的窗口/进程。

**高 DPI**:挂件声明自己为 Per-Monitor-V2 DPI 感知(见
`windows/beacon-widget/app.manifest`),因此灯排在任何 Windows 显示缩放比例
(100%、125%、150%、……)下都能正确布局和渲染,不仅限于 100%——布局完全基于
设备无关单位(`StackPanel` + margin,没有硬编码的像素位置),窗口被拖到缩放
比例不同的显示器上时也会正确重新布局。

## 呈现方式:浮窗 / 托盘 / 双模式

由 `config.json` 中的 `mode` 控制(默认 `"both"`,详见
[`config.md`](config.md)):

| 模式 | 渲染内容 |
|------|--------------|
| `floating` | 只有灯条窗口(见上文"效果呈现") |
| `tray` | 只有系统托盘(通知区域)呈现方式——`combined` 与 `separate` 的区别见下文"托盘样式"。悬停可看到与浮窗相同的单行上下文提示 |
| `both` | 两者同时呈现(默认,便于对比) |

可以从设置菜单(见下文)实时切换模式——无需重启,选择会持久化写回
`config.json`。

## 托盘样式:combined / separate

由 `config.json` 中的 `tray_style` 控制(默认 `"combined"`)——仅在 `mode`
为 `tray` 或 `both` 时才有意义:

| 样式 | 托盘中呈现的内容 |
|-------|--------------------------|
| `combined` | 一个托盘图标:迷你三色灯(三盏灯都画在一个小图标里),与浮窗灯条一样实时更新(默认,这个配置项出现之前的行为不变) |
| `separate` | 三个独立的托盘图标——每盏灯一个(红/黄/绿)——都以全尺寸渲染,直径大约是 `combined` 图标里单个灯珠的 3 倍,因此每盏灯单独看更大、更醒目。每个图标反映的正是该灯自身的 灭/常亮/闪烁 状态,与 `combined` 图标里对应那一盏灯完全一致:灭时是同样偏暗的 `colors.off` 颜色(这样三盏灯始终清晰可见,而不只是"消失了"),点亮时是该灯自己的颜色,闪烁时同样是开/关交替。三者共享同一条单行上下文提示 |

两种样式共享完全相同的右键设置菜单,在你点击的那个图标(或光标)位置打开
(见下文"设置菜单")——在 `separate` 模式下,右键点击三个图标中的任意一个
效果都一样,因为三者都指向同一个共享菜单。

可以从设置菜单的 **Tray Style** 子菜单实时切换样式——无需重启,选择会
持久化写回 `config.json`。切换过程绝不会遗留托盘图标:旧的图标会先被
显式移除(`Shell_NotifyIcon(NIM_DELETE)`),其图标句柄也会被销毁,然后才会
添加新样式的图标(见 `TrayIcon.cs` 的 `TeardownSlots()`)。

每个图标(`separate` 模式下的 3 个,以及 `combined` 模式下的那 1 个)都以
固定的、硬编码的 GUID(`TrayIcon.cs` 中的 `NIF_GUID`/`guidItem`)注册,而
不是默认的 `(hwnd, uID)` 身份标识。这一点很重要,因为这个应用每次启动时
`hwnd` 都是全新的值,如果按 `(hwnd, uID)` 识别图标,Explorer 就会把每次
重启后的图标都当成全新对象、重新从头摆放——导致红/黄/绿的顺序和位置在每次
重启时被打乱。固定的 GUID 让这个身份标识在重启之间保持稳定,于是 Explorer
会保留每个图标在任务栏中的位置,而不是重新洗牌。根据 `NIF_GUID` 的官方语义,
这个身份标识同时也与 exe 的文件路径绑定——这里之所以稳定,是因为 Beacon
安装后的 exe 位于固定路径。如果前一个实例没有正常清理图标就异常退出(崩溃
或被杀死,来不及执行 `Dispose()`),`TrayIcon.cs` 会检测到随之而来的"GUID
已被注册"添加失败,并重试一次(先删除再添加),让新实例依然能拿到自己的
图标。需要说明的是,这只是阻止*非自愿*的重启洗牌——用户手动把某个图标拖到
托盘的其他位置,这个选择依然由用户自己持续做出;手动重新排序始终由 Windows
自己管理。

## 背景透明度

`"background_opacity"`(默认 `1.0`,限制在 `0.0`–`1.0` 之间)**只**控制
外壳 `Border` 自身背景的 alpha 值——也就是灯排后面那块深色底板。三个灯
珠是独立的子级 `Ellipse`,无论这个设置如何都始终以完全不透明的方式渲染,
整个窗口的 `Window.Opacity` 也从不被触碰,所以这个配置项永远不可能把灯本身
调暗:

| `background_opacity` | 效果 |
|-----------------------|--------|
| `1.0`(默认) | 正常不透明的外壳底板,灯保持全亮度 |
| `0.5` | 半透明底板,全亮度的灯叠加在上面 |
| `0.0` | 完全透明的底板——只有边框轮廓 + 三个实心灯珠在桌面背景上可见 |

边框轮廓(`border_thickness`/`border_color`,见下文)无论 `background_opacity`
是多少都始终渲染——它是 `Border` 上独立于 `Background` 的另一个属性,因此
灯的组合即便在 `background_opacity: 0` 时也始终保持一条清晰的边缘,不会
消失在任何壁纸背景中。拖动(抓住某盏灯)、右键(同一个设置菜单)、悬停提示、
以及绿灯的呼吸效果,在任何透明度级别下都完全照常工作——这些都与底板的
绘制方式无关。可以从设置菜单的"Reload config"实时切换生效。

`Window` 本身一直都是完全透明绘制的(`AllowsTransparency` + 透明的
`Background`);`background_opacity` 只缩放外壳内层 `Border` 自身背景画刷的
alpha 通道。这取代了早先的设计——当时一个 `transparent` 布尔值会把底板
彻底去掉,而一个独立的 `opacity` 配置项会把 `Window.Opacity` 应用到*整个*
窗口(外壳和灯一起,错误地把灯也一并调暗了)。把两者合并为一个只作用于
alpha 通道的 `background_opacity` 配置项,彻底消除了这个问题:灯从设计上
就不可能被透明度设置调暗。旧配置文件里如果还留有 `"transparent"`,依然会
被当作兼容回退读取(`true` → `background_opacity: 0`,`false` → `1`),
以保留它原本呈现的外观,但从现在起写入的就是 `background_opacity`,若两个
键同时存在,以它为准。

## 外壳边框

`"border_thickness"`(默认 `2.0`,单位是 DIP;`0` 表示无边框)和
`"border_color"`(默认 `#33383F`,一种深板岩色)会为外壳 `Border` 画出一圈
轮廓,让整体更接近交通灯外壳的框架观感。关键的是,边框**即便在
`background_opacity: 0` 时也依然渲染**——它是独立于外壳背景绘制的另一个
属性,所以就算完全没有底板,灯的组合仍然保有一条清晰的边缘。可以从设置
菜单的"Reload config"实时切换生效。

## 灭灯样式

`"off_style"`(`neutral` | `tinted`,默认 `tinted`)控制*灭*的灯如何渲染:

| 样式 | 灭灯呈现为 |
|-------|-------------------------|
| `neutral` | `colors.off`(纯中性灰)——最初的观感 |
| `tinted` | 该灯**自身**点亮颜色的加深版本(暗红/暗黄/暗绿)——就像真实交通灯不亮时那层带色的灯罩一样,通过把点亮色的 RGB 向黑色方向缩放计算得出(`BeaconConfig.Darken`) |

在每一处渲染灯的地方都会应用——浮窗挂件以及两种托盘样式(`combined` 和
`separate`)——都通过同一个 `Darken()` 机制,但**亮度并不完全一致**。浮窗
挂件使用 `Darken()` 的默认约 40% 系数。每种托盘样式则各自调了一个更亮的
系数(约 55%),这是针对该呈现表面本身的渲染问题做的调整,而不是挂件本身
的问题:

- `combined`——三个迷你灯挤在一个 32px 的图标里,没有空间为每盏灯单独设
  背景衬底(见下文),因此同样亮度的暗色灭灯直接叠在托盘自身背景上,在深色
  任务栏上会显得不够清晰;更亮的系数弥补了因为没有衬底而损失的对比度
  (`TrayIcon.ResolveCombinedOffHex`)。
- `separate`——每盏灯都有自己的衬底(不存在衬底损失的问题),但 Windows
  自身还会把这个 32px 的图标再缩小到通知区域实际显示图标的尺寸(通常是
  16x16),在挂件默认的约 40% 系数下,暗红和暗黄在 RGB 上足够接近(红色
  通道相近、共享亮度也偏低),经过这第二次仅在托盘发生的缩放之后会读成几乎
  一样的浑浊棕色;更亮的系数能让每盏灯的色相在这次缩放之后依然清晰可辨
  (`TrayIcon.ResolveSeparateOffHex`)。

目前这两个仅托盘使用的系数恰好落在同一个值(约 55%)——这只是两个各自独立
调优出来的可辨识度下限恰好重合,并不是共享同一个常量;它们在 `TrayIcon.cs`
里各有自己命名的系数,可以独立调整。浮窗挂件自身的灭灯不受两者中任何一个
影响。可以从设置菜单的"Reload config"实时切换生效。

**不透明模式下的对比度**:在 `background_opacity: 1`(默认的不透明观感)
下,外壳底板是接近纯黑的 `#141416`,每盏灯无论亮灭都带有一圈细微的中灰板岩色
镶边(`MainWindow.MakeDot` 的 `Stroke`)——配合上文约 40% 的染色亮度(从早先
约 28% 调高而来,那个数值太接近外壳自身的亮度),`tinted` 灭灯样式能与外壳
清晰区分开,而不是融进外壳里。这圈镶边在任何 `background_opacity` 级别下
都存在,包括 `0`。这是一次刻意的三管齐下调优(底板深度 + 染色系数 + 镶边),
而不是单一的一个开关——三者各自从不同方向缓解同一个"tinted 灭灯读起来与
外壳难以区分"的问题,单独任何一项改动都不足以被判定为足够干净的解决方案。

**托盘图标有自己的一套对比度修正。** 系统托盘的灯图标画在一块裸露的 32px
画布上,背后没有挂件外壳。`separate`(`RenderSingleLampPng`)会在其单个灯
后面画一小块深色圆形衬底,再加上同样的镶边描边,因为单个灯独占一个图标,
有充裕的空间容纳衬底。`combined`(`RenderCombinedPng`)则跳过了这块衬底
矩形——三个迷你灯挤在同一块 32px 画布上,加上完整衬底会显得局促、糊成一片
——只保留每盏灯的镶边,转而用它自己更亮的灭灯染色系数来弥补(见上文)。
两种样式的镶边描边本身是一样的,都发生在 Windows 把图标合成到任务栏之前。
详见 `TrayIcon.cs` 的 `HousingBrush`/`LampRingPen`/`LampRingBrush`。

## 固定到所有虚拟桌面

一个普通的 WPF 窗口(浮窗灯条正是如此)只会显示在它被创建时所在的那个虚拟
桌面上——切换桌面它就消失了,直到你切回来。`"pin_all_desktops"`(默认
`true`)会把它固定住,让它跟着你到处走,就像托盘图标一直以来的行为一样
(托盘图标天生就是跨桌面的;这个配置项只对浮窗挂件有意义)。

这是针对一个**未文档化**的 Windows COM 接口实现的——Windows 并没有公开/
有文档记录的 API 用来"让这个窗口显示在每个虚拟桌面上"——所以请把它当作
尽力而为,而非保证:

- 成功时:浮窗挂件会显示在每个虚拟桌面上,与托盘图标一致。
- 失败时(不受支持的 Windows 版本,或未来某次 Windows 更新更换了底层 COM
  接口的标识符——这种情况迟早会发生):挂件会静默回退到普通的单桌面行为,
  在共享调试日志中追加一行记录(与 hook 对比表中同一个文件——
  `%TEMP%\claude-beacon\debug.log` / `${TMPDIR:-/tmp}/claude-beacon/debug.log`
  ——详见 [`event-schema.md`](event-schema.md)),挂件的其他部分不受任何
  影响。固定操作只在启动时尝试一次,而且严格排在窗口/计时器/轮询循环都已
  启动之后——从设计上讲,它完全没有能力阻塞启动或让挂件崩溃(完整契约见
  `windows/beacon-widget/VirtualDesktopPin.cs`)。

设置 `"pin_all_desktops": false` 可以完全跳过这次尝试(不发起任何 COM
调用)。这个配置只在启动时应用一次——修改后需要重新启动挂件才能生效,
"Reload config"(只会实时重新应用渲染/计时相关配置项)对它不起作用。

无头方式验证优雅降级保证(不需要真实的 Windows 虚拟桌面)——完整示例见
[`install.md`](install.md)"手动测试"一节中的 `--selftest-pin`。

## 设置菜单

右键点击浮窗**或**托盘图标都会弹出同一个菜单,并且会在你点击的位置打开——
浮窗自己的位置,或者托盘/光标所在的位置,绝不是固定在屏幕的某个角落:

- **Mode**——Floating / Tray / Both(单选形式;实时切换,持久化写回
  `config.json`)
- **Tray Style**——Combined / Separate(单选形式;只有在 Mode 为 Tray 或
  Both 时才有可见效果,但在切换到那两种模式之前也始终可以先设置好——实时
  切换,持久化写回 `config.json`;详见上文"托盘样式:combined / separate"）
- **Open config…**——用操作系统默认编辑器打开 `config.json`(如果文件还
  不存在,会先写入完整的带注释模板——见 [`config.md`](config.md)）
- **Reload config**——重新读取 `config.json` 并立即应用(轮询/闪烁间隔、
  防抖、颜色、停靠角落、过期/丢弃分钟数、模式、托盘样式、working 效果、
  背景透明度、边框粗细/颜色、灭灯样式),无需重启挂件
- **Quit**

## 挂件渲染——设计决策

- **绿灯常亮,不闪烁。** 绿色是最常见/默认的"点亮"状态——只要有东西在跑
  它就亮着,是日常状态——因此把闪烁保留给红灯(召唤)和黄灯短暂的后台完成
  提醒闪光,能让挂件在同时有多个会话仅仅是在后台运行时保持"安静"。
- **灯的位置和颜色固定;唯一可配置的是"哪种状态"触发哪盏灯。** 三盏物理
  灯永远是红/黄/绿,从左到右,始终如此——只有*哪个会话状态*点亮哪盏灯是
  `LampReducer` 中固定的映射(`waiting`→红,`bg_done`→黄,`working`→绿),
  而 `BeaconConfig` 的 `colors.*` 配置项是按灯命名的(`red`/`amber`/`green`/
  `off`),不是按状态命名,所以重新设置某盏灯的颜色永远不会意味着改变触发
  它的条件。
- **默认紧凑,悬停才显示上下文。** 浮窗挂件只显示三盏灯,尺寸贴合灯排自身
  测量出的内容——没有内嵌标签,窗口也就永远不需要变宽。单行的 `who — task`
  上下文改用原生 WPF 的 `ToolTip` 呈现,悬停即可看到。
- **窗口尺寸显式设置,而非通过 `SizeToContent`。** 在这种具体的窗口形态下
  (`WindowStyle.None` + `AllowsTransparency=true`,且是 PerMonitorV2 DPI
  感知),WPF 的 `SizeToContent.WidthAndHeight` 会产生一个明显比自身测量内容
  更宽/更高的窗口(经过插桩抓取验证:外壳测量结果是 82×30 DIP,而自动
  调整大小的窗口在 125% 缩放下变成了约 133×38 DIP)——随后每个元素都会
  拉伸去填满这个偏大的窗口,而由于水平方向的 `StackPanel` 不会让子元素
  居中,多出来的空间全部落在了最后一盏(绿)灯右侧,变成一块死气沉沉的外壳。
  `MainWindow` 改为自己测量外壳、并根据测得的 `DesiredSize` 设置
  `Width`/`Height`(`SizeWindowToHousing()`)——WPF 的布局始终基于 DIP,所以
  这个做法在任何 DPI 缩放比例下都是正确的,不需要额外的按 DPI 特判逻辑。
- **托盘图标使用原始的 `Shell_NotifyIcon` P/Invoke,而不是
  `System.Windows.Forms.NotifyIcon`。** 为了拿到 `NotifyIcon` 而加上
  `<UseWindowsForms>true</UseWindowsForms>`,会自动生成一条 `global using
  System.Windows.Forms;`,与本项目已有的(来自 `UseWPF` 的)`global using
  System.Windows;` 并存——两个命名空间都定义了 `Application`,这会让
  `Program.cs`/`MainWindow.cs` 里每一处不加限定的 `Application` 引用都变成
  歧义符号的编译错误。坚持只用 WPF + Win32 互操作(`TrayIcon.cs`)彻底避开
  了这个回归风险,并且让托盘图标的右键菜单可以复用浮窗挂件本身使用的那个
  *同一个* WPF `ContextMenu` 实例(通过 `PlacementMode.AbsolutePoint` 展示,
  经由窗口的逐显示器 DPI 变换,把物理光标位置换算成设备无关单位,使其在
  任何显示缩放比例下都能精准落在光标处),而不需要维护第二个、与之并行的
  WinForms 菜单去保持同步。
- **托盘图标 + 呈现模式。** `mode: "floating" | "tray" | "both"`(默认
  `both`)控制哪些呈现方式渲染,让偏好只用托盘、而不用浮窗灯条的人也有
  这个选择。
- **托盘样式:一个图标还是三个。** `tray_style: "combined" | "separate"`
  (默认 `combined`)控制托盘呈现是沿用最初的单个迷你三色灯图标,还是三个
  独立的、全尺寸的单灯图标(灯珠直径约为迷你图标里灯珠的 3 倍),供那些
  希望托盘信号比 combined 图标在那个尺寸下更大更醒目的人使用。
  `TrayIcon.cs` 把这个功能实现为一组图标"槽位"(`combined` 为 1 个,
  `separate` 为 3 个),它们共享同一个 hwnd 和回调消息——所以无论哪种样式,
  在任意图标上右键都会打开同一个共享设置菜单——并且在切换样式时会先拆除
  每个槽位的 `Shell_NotifyIcon`/`HICON`,再重建列表,因此切换样式(或退出)
  绝不会遗留托盘图标。
- **托盘图标身份是固定的 GUID,而不是 `(hwnd, uID)`。** 原因见上文"托盘
  样式:combined / separate"(`hwnd` 每次启动都是全新的,如果没有固定的
  身份标识可以锚定,就会导致托盘图标顺序/位置在每次重启时被打乱),以及
  前一个崩溃实例遗留的过期 GUID 添加失败是如何被重试的。
- **`background_opacity` 是外壳绘制的 alpha 值,不涉及命中测试的改动,也
  从不触及灯本身。** 由于窗口的可命中测试区域从未与外壳的绘制方式绑定在
  一起,拖动和右键在任何透明度级别下都能在同一区域正常工作——不需要单独
  的点击穿透逻辑。完整原理见上文"背景透明度"。
- **外壳边框独立于外壳背景。** WPF 的 `Border` 控件把 `Background` 与
  `BorderBrush`/`BorderThickness` 作为两个独立属性暴露出来——
  `background_opacity` 只作用于 `Background`,所以 `border_thickness`/
  `border_color` 无论如何都会继续渲染,即便在 `background_opacity: 0` 时,
  灯的组合也保有清晰的边缘。
- **`off_style: "tinted"` 是推导出颜色,而不是再加 3 个配置项。** tinted
  灭灯样式是从该灯自身的点亮色(`BeaconConfig.Darken`,缩放到约 40% 亮度)
  计算出来的,而不是要求在 `config.json` 里再单独提供三种"变暗"颜色——
  这样一套自定义的 `colors.*` 配色方案(见 [`config.md`](config.md))就能
  自动获得匹配的 tinted 灭灯样式,不需要额外维护任何东西去保持同步。
- **三种状态(`working`/`waiting`/`bg_done`)而不是两种。** 按主会话追踪
  一个活跃子任务计数,让 hook 能区分"主回合结束且没有任何任务在跑"
  (`waiting`,红)、"还有子任务在跑"(`working`,绿)与"你离开的时候最后一个
  子任务刚完成"(`bg_done`,黄)。`Notification` 把这个计数与 `main_turn`
  结合起来判断:一次真正的回合中输入/权限请求(`main_turn == working`)
  永远是 `waiting`(红),不论计数是多少——此刻卡住的是主回合本身,而不是
  子任务。只有当 `main_turn` 已经 `ended` 时,计数才用来区分"子任务仍在
  忙碌时的一次空闲提醒"(保持 `working`,不误报红灯)与"确实空闲、轮到你了"
  (`waiting`)。完整规范见上文的状态机。
- **挂件会记住你拖动到的位置。** 浮窗挂件在拖动结束时把位置持久化写入
  `config.json`(`window_x`/`window_y`),下次启动时恢复——详见
  [`config.md`](config.md)中的"窗口位置"一节。首次运行的默认停靠边距是
  距屏幕边缘 36px。
- **应用图标通过 `ApplicationIcon` 和 WPF `Window.Icon` 双通道接入。**
  csproj 里的 `ApplicationIcon` 只设置编译出的 exe 自身的文件图标
  (Explorer 里 `beacon-widget.exe` 显示的图标);它不会影响*运行中窗口*的
  标题栏 / Alt-Tab 缩略图。`beacon.ico` 同时作为 WPF `Resource` 嵌入,并
  在窗口构造时通过 `pack://` URI 加载进 `Window.Icon`
  (`MainWindow.LoadAppIcon()`),这样两处都由同一个源文件覆盖。
- **`InvariantGlobalization` 保持关闭。** WPF 打开任何 `ContextMenu`/
  `Popup`/`ToolTip` 都需要区域文化数据,而挂件会打开好几处这样的界面
  (两个呈现表面各自的设置菜单、悬停提示)——所以这一项在 csproj 里保持
  禁用,而不是针对每个弹出层单独特判。

## 闭环组合表

下面是一个会话的灯贡献如何随一整个回合演变的速查表,包括中途绕道一次
子任务的情形:

| # | 事件 | `main_turn` | 活跃计数 | 写入的 `state` | 点亮的灯 |
|---|-------|-------------|---------------|------------------|----------|
| 1 | `UserPromptSubmit` | working | 0 | `working` | 绿 |
| 2 | `SubagentStart` | working | 1 | `working` | 绿 |
| 3 | `Stop`(主回合结束,子任务仍在跑) | ended | 1 | `working` | 绿 |
| 4 | `SubagentStop`(最后一个完成) | ended | 0 | `bg_done` | 黄(短暂闪烁后转常亮) |
| 5 | `UserPromptSubmit`(下一回合) | working | 0 | `working` | 绿(清除黄灯) |

同样是后台完成的这条路径,但用户不在场,Claude Code 自身空闲的"等待输入"
`Notification` 在他们回来之前先触发了——黄色信号必须能扛过这次通知(这正是
本节要说明的修复点):

| # | 事件 | `main_turn` | 活跃计数 | 写入的 `state` | 点亮的灯 |
|---|-------|-------------|---------------|------------------|----------|
| 1 | `UserPromptSubmit` | working | 0 | `working` | 绿 |
| 2 | `SubagentStart` | working | 1 | `working` | 绿 |
| 3 | `Stop`(主回合结束,子任务仍在跑) | ended | 1 | `working` | 绿 |
| 4 | `SubagentStop`(最后一个完成) | ended | 0 | `bg_done` | 黄 |
| 5 | `Notification`(空闲、什么都没在跑——本该意味着 `waiting`) | ended | 0 | 不变——未写入 sid 文件 | 黄(保持不变,**不**被打回红灯) |
| 6 | `UserPromptSubmit`(用户回来了) | working | 0 | `working` | 绿(清除黄灯) |

再看更简单的、没有子任务的路径:

| # | 事件 | `main_turn` | 活跃计数 | 写入的 `state` | 点亮的灯 |
|---|-------|-------------|---------------|------------------|----------|
| 1 | `UserPromptSubmit` | working | 0 | `working` | 绿 |
| 2 | `Stop` | ended | 0 | `waiting` | 红 |
| 3 | `UserPromptSubmit`(你回应了) | working | 0 | `working` | 绿(清除红灯) |

再看一次回合中的权限提示:

| # | 事件 | `main_turn` | 活跃计数 | 写入的 `state` | 点亮的灯 |
|---|-------|-------------|---------------|------------------|----------|
| 1 | `UserPromptSubmit` | working | 0 | `working` | 绿 |
| 2 | `Notification`(需要权限) | working | 0 | `waiting` | 红 |
| 3 | `Stop`(回合最终结束) | ended | 0 | `waiting` | 红(不变) |

再看一次真正的回合中权限请求,同时子任务仍在运行(本节要说明的修复点——
这里必须显示红灯:此刻主回合本身正卡在等用户响应,无论后台子任务当下在做
什么都不影响这一点):

| # | 事件 | `main_turn` | 活跃计数 | 写入的 `state` | 点亮的灯 |
|---|-------|-------------|---------------|------------------|----------|
| 1 | `UserPromptSubmit` | working | 0 | `working` | 绿 |
| 2 | `SubagentStart` | working | 1 | `working` | 绿 |
| 3 | `Notification`(需要权限,子任务仍在跑) | working | 1 | `waiting` | 红——`main_turn == working` 胜过子任务计数 |
| 4 | `SubagentStop`(子任务完成) | working | 0 | `working` | 绿 |
| 5 | `Stop`(回合最终结束) | ended | 0 | `waiting` | 红(不变) |

再看一次在回合已经结束*之后*才触发的空闲"等待输入"提醒,此时子任务仍在
运行(此前那个误报修复在这里同样成立——灯必须保持绿色而不是翻红,因为这
不是一次真正的回合中请求,后台工作也确实还在进行):

| # | 事件 | `main_turn` | 活跃计数 | 写入的 `state` | 点亮的灯 |
|---|-------|-------------|---------------|------------------|----------|
| 1 | `UserPromptSubmit` | working | 0 | `working` | 绿 |
| 2 | `SubagentStart` | working | 1 | `working` | 绿 |
| 3 | `Stop`(主回合结束,子任务仍在跑) | ended | 1 | `working` | 绿 |
| 4 | `Notification`(空闲,子任务仍在跑) | ended | 1 | `working` | 绿(保持点亮——**不是**红灯) |
| 5 | `SubagentStop`(子任务完成) | ended | 0 | `bg_done` | 黄 |
| 6 | `Notification`(空闲,此刻什么都没在跑) | ended | 0 | `waiting` | 红 |

## 未来可能的增强

- **以错误退出的子任务**:目前 `exit_reason == "error"` 的 `SubagentStop`
  与正常完成一视同仁(同样写 `bg_done`,黄灯)。为失败的后台子任务设计一个
  独立的信号(例如专门的红色/等待条件)是一个合理的未来增强方向,目前尚未
  实现。
</content>
