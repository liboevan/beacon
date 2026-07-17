# Beacon

> English: [English version](README.en.md)

Beacon 是 Claude Code 的环境状态挂件：在 Windows 上常驻置顶的 **三色信号灯**,
把所有并发的 Claude Code 会话(跨仓库、跨 agent)归纳为一句话——是否有会话
在等你、是否有会话在你没盯着的时候悄悄在后台完成了、还是都仍在跑——不需要
逐个会话去看列表。

## 三色灯速查表

| 灯 | 状态 | 含义 |
|------|-------|---------|
| 🔴 红 | `waiting` | 需要你——回合已结束且没有任何任务在跑,或触发了权限/输入提示 |
| 🟡 黄 | `bg_done` | 某个后台子任务在你已经不再盯着这个回合之后完成了 |
| 🟢 绿 | `working` | 忙碌中——主回合正在进行,或仍有子任务在后台运行 |

完整状态机与渲染规则见 [`docs/lamp-semantics.md`](docs/lamp-semantics.md)。

## 快速开始

```bash
# 1. 构建挂件(Windows exe,通过 Docker 构建——本机不需要装 .NET)
cd /path/to/beacon
./build-widget.sh

# 2. 把 hook 接入 Claude Code 的 settings.json(WSL 或 原生 Windows 均可——
#    具体粘贴的代码块见 docs/install.md,也可以用可选的安装脚本)

# 3. 运行挂件
& "C:\path\to\beacon\windows\beacon-widget\publish\beacon-widget.exe"
```

不论 Claude Code 跑在 WSL 里还是原生 Windows 上,Beacon 都能用;挂件本身
始终跑在 Windows 上。两种拓扑的完整安装步骤、前置条件、卸载方式和手动测试
见 [`docs/install.md`](docs/install.md)。

## 文档索引

| 文档 | 内容 |
|-----|--------|
| [`docs/lamp-semantics.md`](docs/lamp-semantics.md) | 权威规范——三色灯模型、hook 端的每会话状态机、挂件渲染(浮窗/托盘/双模式、托盘样式、背景透明度、边框、灭灯样式、固定到所有虚拟桌面)、完整示例 |
| [`docs/config.md`](docs/config.md) | `config.json` 全量配置项参考(JSONC 支持、首次运行模板、窗口位置记忆) |
| [`docs/install.md`](docs/install.md) | 两种主机拓扑、前置条件、两种拓扑各自的安装/卸载(手动 + 安装脚本)、挂件构建、手动测试、仓库目录结构 |
| [`docs/event-schema.md`](docs/event-schema.md) | 每会话 JSON 契约、hook 消费的 5 个 Claude Code 事件、toast 通知、两个 hook 变体(bash / PowerShell)的对等关系 |

## 设计决策(摘要)

- **两个独立部件,一份契约。** hook 和挂件从不直接互相调用——它们只约定
  好每会话 JSON 文件的字段形状。详见 [`docs/event-schema.md`](docs/event-schema.md)。
- **三种状态而非两种**(`working`/`waiting`/`bg_done`),这样当你不在场时
  某个子任务完成会点亮黄灯,而不是误报成红灯。详见
  [`docs/lamp-semantics.md`](docs/lamp-semantics.md)。
- **hook 绝不抛错。** 每一次写文件、每一次子进程调用都被包裹起来,失败时
  静默处理——hook 始终以退出码 0 结束,绝不阻塞或打断 Claude Code 的一个
  回合。
- **编译型 C# WPF 挂件,在 Docker 里构建。** 构建和运行都不依赖本机安装
  .NET;带单实例保护;声明 Per-Monitor-V2 高 DPI 感知。详见
  [`docs/install.md`](docs/install.md)。
- **安装以手动为先。** 直接粘贴进 `settings.json` 的代码块是主要路径;
  合并式安装脚本只是可选的便利工具,且从不做静默改动。详见
  [`docs/install.md`](docs/install.md)。
</content>
