namespace DimensionDesk.Poc;

internal sealed class TargetWindow : Form
{
    private readonly string role;
    private int operations;

    internal static string TitleFor(string role) => $"DimensionDesk 技術実証・{role}";

    internal TargetWindow(string role)
    {
        this.role = role;
        Text = TitleFor(role);
        Name = $"窓-{role}";
        AccessibleName = Text;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(380, 230);

        var bounds = Screen.PrimaryScreen!.WorkingArea;
        var x = role switch { "Codex" => 400, "Claude" => 800, _ => 20 };
        var y = 70;
        if (x + Width > bounds.Right) x = Math.Max(bounds.Left, bounds.Right - Width);
        if (x < bounds.Left) x = bounds.Left;
        Location = new Point(x, Math.Min(bounds.Bottom - Height, bounds.Top + y));

        var description = new Label
        {
            AutoSize = false,
            Text = role == "人間"
                ? "人間用の試験窓です。あ だけを入力します。"
                : $"{role} 用の試験窓です。設定されたテスト値だけを使用します。",
            Location = new Point(18, 18),
            Size = new Size(330, 32)
        };
        var field = new TextBox
        {
            Name = "入力欄",
            AccessibleName = $"{role}の入力欄",
            Text = role == "人間" ? "" : $"POC-{role}-BASE",
            Location = new Point(18, 63),
            Size = new Size(330, 30),
            TabIndex = 0
        };
        var button = new Button
        {
            Name = "加算ボタン",
            AccessibleName = $"{role}の加算ボタン",
            Text = "操作を1回記録",
            Location = new Point(18, 108),
            Size = new Size(150, 36),
            TabIndex = 1
        };
        var count = new Label
        {
            Name = "操作回数",
            AccessibleName = $"{role}の操作回数: 0",
            Text = "操作回数: 0",
            Location = new Point(185, 116),
            Size = new Size(170, 24),
            TabIndex = 2
        };
        button.Click += (_, _) =>
        {
            operations++;
            count.Text = $"操作回数: {operations}";
            count.AccessibleName = $"{role}の操作回数: {operations}";
        };
        Controls.AddRange([description, field, button, count]);
        if (role == "人間") Shown += (_, _) => ActiveControl = field;
    }
}
