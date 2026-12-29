using EdgeSense.Core.Ai;

namespace EdgeSense.Shell.Windows;

/// <summary>
/// Lightweight in-memory session state hoisted out of <see cref="DrawerWindow"/> so 60-second idle
/// window recycling can release the heavy WPF visual tree and thumbnails without losing the user's
/// active tab or multi-turn AI page summary conversation.
/// </summary>
public sealed class DrawerSessionState
{
    public const string DefaultSummarySourceTitle = "当前屏幕";
    public const string DefaultSummarySourceMeta = "点击上方按钮或右侧「总结当前页」捕获当前窗口";

    public DrawerTab ActiveTab { get; set; } = DrawerTab.SmartShelf;
    public bool HasActivePageContext { get; set; }
    public string SummarySourceTitle { get; set; } = DefaultSummarySourceTitle;
    public string SummarySourceMeta { get; set; } = DefaultSummarySourceMeta;
    public string ConversationText { get; set; } = string.Empty;
    public List<AiChatMessage> AiChatHistory { get; } = [];
}
