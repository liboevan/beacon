using System.Globalization;

namespace Beacon;

// UI language. Text is written in English where it is used, and T() returns
// the Chinese version when Chinese is active; text with no entry (a session's
// own words, for one) comes back unchanged.
public static class Loc
{
    public static bool Chinese { get; private set; }

    // "zh" | "en" | anything else = follow the Windows display language.
    public static void Set(string language) => Chinese = language switch
    {
        "zh" => true,
        "en" => false,
        _ => CultureInfo.InstalledUICulture.TwoLetterISOLanguageName == "zh"
            || CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh",
    };

    public static string T(string en) => Chinese && Zh.TryGetValue(en, out var zh) ? zh : en;

    internal static readonly Dictionary<string, string> Zh = new()
    {
        // settings menu
        ["Lamp guide"] = "灯语说明",
        ["Mode"] = "显示方式",
        ["Floating"] = "浮窗",
        ["Tray"] = "托盘",
        ["Both"] = "浮窗和托盘",
        ["Tray Style"] = "托盘样式",
        ["Combined"] = "合并为一个图标",
        ["Separate"] = "每盏灯一个图标",
        ["Size"] = "大小",
        ["Panel width"] = "面板宽度",
        ["(default)"] = "（默认）",
        ["(custom)"] = "（自定义）",
        ["Sources"] = "数据源",
        ["No sources configured"] = "未配置数据源",
        ["(unnamed source)"] = "（未命名）",
        ["ago"] = "前",
        ["Language · 语言"] = "语言 · Language",
        ["Follow Windows"] = "跟随系统",
        ["Open config…"] = "打开配置文件…",
        ["Reload config"] = "重新加载配置",
        ["Quit"] = "退出",
        ["{0} open · click for the list"] = "共 {0} 个会话 · 单击查看",
        ["Beacon — idle"] = "Beacon — 空闲",

        // queue
        ["NEEDS YOU"] = "需要你",
        ["FINISHED"] = "已结束",
        ["RUNNING"] = "进行中",
        ["SAFE TO CLOSE"] = "可以关闭",
        ["No open sessions"] = "没有打开的会话",
        ["session"] = "会话",
        ["Permission: "] = "等待批准：",
        ["waiting for approval"] = "一次工具调用",
        ["Needs your decision"] = "需要你决策",
        ["Waiting on: "] = "在等：",
        ["Waiting on something"] = "在等其他事情",
        ["Background task running"] = "后台任务进行中",
        ["Claude has a question"] = "Claude 有问题要问你",
        ["Plan ready for approval"] = "计划已写好，等你批准",
        ["No jump: this session is not in a zellij pane on this machine"] = "无法跳转：这个会话不在本机的 zellij pane 里",
        ["now"] = "刚刚",
        ["m"] = " 分钟",
        ["h"] = " 小时",
        ["d"] = " 天",
        ["s"] = " 秒",

        // lamp guide
        ["Red, blinking"] = "红灯闪烁",
        ["A session is waiting for your answer: permission, question or decision"] = "有会话在等你答复：权限、提问或决策",
        ["Red, steady"] = "红灯常亮",
        ["A turn just ended, your move"] = "一个回合刚结束，轮到你了",
        ["Amber"] = "黄灯",
        ["A background task finished while you were away"] = "你离开时，后台任务完成了",
        ["Green"] = "绿灯",
        ["Working, or a background task is still running"] = "正在工作，或后台任务还没跑完",
        ["All off"] = "全灭",
        ["Nothing needs attention"] = "没有需要关注的会话",
        ["Border pulsing"] = "边框闪动",
        ["Blue-grey: some sources unreachable. Light grey: all of them"] = "蓝灰色：部分数据源连不上；浅灰色：全部连不上",
    };
}
