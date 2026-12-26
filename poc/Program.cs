using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace DimensionDesk.Poc;

internal static class Program
{
    private static readonly string[] Roles = ["人間", "Codex", "Claude"];
    private static readonly string ResultPath = Path.Combine(Path.GetTempPath(), "DimensionDesk.Poc.result.txt");
    private static string? targetExecutablePath;

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Length == 2 && args[0] == "--window")
        {
            Application.Run(new TargetWindow(args[1]));
            return 0;
        }

        if (args.Length == 1 && args[0] == "--start") return StartWindows();
        if (args.Length == 1 && args[0] == "--stop") return CloseWindows();
        if (args.Length == 1 && args[0] == "--probe") return Probe("full");
        if (args.Length == 1 && args[0] == "--probe-value") return Probe("value");
        if (args.Length == 1 && args[0] == "--probe-invoke") return Probe("invoke");
        if (args.Length == 3 && args[0] is "--probe-value-native" or "--probe-invoke-native" or "--probe-native")
        {
            if (!bool.TryParse(args[1], out var autoSetFocus))
                return Fail("AutoSetFocusの値には true または false を指定してください。");
            targetExecutablePath = Path.GetFullPath(args[2]);
            if (!File.Exists(targetExecutablePath)) return Fail("指定した対象プログラムが存在しません。");
            var operation = args[0] switch
            {
                "--probe-value-native" => "value",
                "--probe-invoke-native" => "invoke",
                _ => "full"
            };
            return Probe($"native-{operation}-{autoSetFocus.ToString().ToLowerInvariant()}", autoSetFocus);
        }

        return Fail("--start / --probe / --stop を指定してください。");
    }

    private static int StartWindows()
    {
        foreach (var role in Roles)
        {
            var matches = Native.FindWindowsByTitle(TargetWindow.TitleFor(role));
            if (matches.Count != 0)
                return Fail($"「{role}」と同じタイトルの窓が既にあります。誤操作を避けるため起動しません。");
        }

        var executable = Application.ExecutablePath;
        foreach (var role in new[] { "Codex", "Claude", "人間" })
        {
            var start = new ProcessStartInfo(executable) { UseShellExecute = true };
            start.ArgumentList.Add("--window");
            start.ArgumentList.Add(role);
            Process.Start(start);

            var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
            while (DateTimeOffset.UtcNow < deadline)
            {
                var matches = Native.FindWindowsByTitle(TargetWindow.TitleFor(role));
                if (matches.Count == 1 && IsOwnedWindow(matches[0])) break;
                if (matches.Count > 1)
                    return Fail($"「{role}」の試験窓を一意に識別できません。起動を中止しました。");
                Thread.Sleep(50);
            }
            var ready = Native.FindWindowsByTitle(TargetWindow.TitleFor(role));
            if (ready.Count != 1 || !IsOwnedWindow(ready[0]))
                return Fail($"「{role}」の試験窓を8秒以内に確認できませんでした。");
        }
        return WriteResult(["人間・Codex・Claude の専用試験窓を起動しました。", "結果ファイル: " + ResultPath]);
    }

    private static int CloseWindows()
    {
        var closed = 0;
        foreach (var role in Roles)
        {
            foreach (var handle in Native.FindWindowsByTitle(TargetWindow.TitleFor(role)))
            {
                if (!IsOwnedWindow(handle)) continue;
                if (Native.PostMessage(handle, 0x0010, IntPtr.Zero, IntPtr.Zero)) closed++;
            }
        }
        return WriteResult([$"この試験プログラムが所有する窓へ終了要求を送りました。対象数: {closed}"]);
    }

    private static int Probe(string mode, bool? nativeAutoSetFocus = null)
    {
        var windows = new Dictionary<string, AutomationElement>();
        var handles = new Dictionary<string, IntPtr>();
        foreach (var role in Roles)
        {
            var matches = AutomationElement.RootElement.FindAll(TreeScope.Children,
                new PropertyCondition(AutomationElement.NameProperty, TargetWindow.TitleFor(role)));
            if (matches.Count != 1)
                return Fail($"「{role}」の対象を一意に確認できません。件数: {matches.Count}。操作していません。");

            var window = matches[0];
            var handle = new IntPtr(window.Current.NativeWindowHandle);
            if (handle == IntPtr.Zero || !IsOwnedWindow(handle) || Native.GetWindowTitle(handle) != TargetWindow.TitleFor(role))
                return Fail($"「{role}」の窓がこの試験プログラム所有と確認できません。操作していません。");
            windows.Add(role, window);
            handles.Add(role, handle);
        }

        if (Native.GetForegroundWindow() != handles["人間"])
            return Fail("最初に「人間」窓を前面にしてください。");

        try
        {
            var humanField = Find(windows["人間"], "入力欄");
            var humanPattern = (ValuePattern)humanField.GetCurrentPattern(ValuePattern.Pattern);
            var humanBeforeLength = humanPattern.Current.Value.Length;
            var humanFocusBefore = humanField.Current.HasKeyboardFocus;
            if (!humanFocusBefore)
                return Fail("開始時に人間用の入力欄へキーボードフォーカスがありません。操作していません。");
            var humanFieldHandle = new IntPtr(humanField.Current.NativeWindowHandle);
            if (humanFieldHandle == IntPtr.Zero)
                return Fail("人間用の入力欄のフォーカスを追跡できません。操作していません。");
            foreach (var role in new[] { "Codex", "Claude" })
            {
                var initialValue = ((ValuePattern)Find(windows[role], "入力欄")
                    .GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
                var initialCount = Find(windows[role], "操作回数").Current.Name;
                if (initialValue != $"POC-{role}-BASE" || initialCount != $"{role}の操作回数: 0")
                    return Fail($"{role} の試験窓が初期状態ではありません。操作を開始しません。--stop の後に --start を実行してください。");
            }
            if (!Native.TryCursorPosition(out var cursorBefore))
                return Fail("カーソル位置を取得できませんでした。結果を判定していません。");

            var foregroundEvents = new ConcurrentQueue<string>();
            var focusEvents = new ConcurrentQueue<string>();
            var focusTargets = new Dictionary<IntPtr, string> { [humanFieldHandle] = "人間欄" };
            foreach (var role in new[] { "Codex", "Claude" })
            {
                var fieldHandle = new IntPtr(Find(windows[role], "入力欄").Current.NativeWindowHandle);
                var buttonHandle = new IntPtr(Find(windows[role], "加算ボタン").Current.NativeWindowHandle);
                if (fieldHandle != IntPtr.Zero) focusTargets[fieldHandle] = $"{role}入力欄";
                if (buttonHandle != IntPtr.Zero) focusTargets[buttonHandle] = $"{role}ボタン";
            }
            using var foregroundHook = new Native.ForegroundHook(handles, focusTargets, foregroundEvents, focusEvents);
            var cancellation = new CancellationTokenSource();
            var started = DateTimeOffset.Now;
            var setValue = mode is "full" or "value" || mode.StartsWith("native-value-", StringComparison.Ordinal) || mode.StartsWith("native-full-", StringComparison.Ordinal);
            var invoke = mode is "full" or "invoke" || mode.StartsWith("native-invoke-", StringComparison.Ordinal) || mode.StartsWith("native-full-", StringComparison.Ordinal);
            var actions = new[] { "Codex", "Claude" }.Select(role => Task.Run(() =>
                Apply(role, handles[role], setValue, invoke, nativeAutoSetFocus, cancellation.Token))).ToArray();

            var completed = PumpUntil(actions, TimeSpan.FromSeconds(12));
            if (!completed)
            {
                cancellation.Cancel();
                PumpUntil(actions, TimeSpan.FromSeconds(2));
                return Fail($"UI Automation操作が12秒以内に完了しませんでした。成功とは判定しません。進行中のWindows API呼び出しは中断できない場合があります。結果ファイル: {ResultPath}");
            }

            try { Task.WaitAll(actions); }
            catch (AggregateException ex)
            {
                cancellation.Cancel();
                return Fail($"UI Automation操作に失敗しました。成功とは判定しません。理由: {ex.GetBaseException().Message}");
            }

            PumpFor(TimeSpan.FromMilliseconds(300));
            EnsureOwnedWindows(handles);
            var humanAfterLength = ((ValuePattern)Find(windows["人間"], "入力欄")
                .GetCurrentPattern(ValuePattern.Pattern)).Current.Value.Length;
            var humanFocusAfter = Find(windows["人間"], "入力欄").Current.HasKeyboardFocus;
            if (!Native.TryCursorPosition(out var cursorAfter))
                return Fail("終了時のカーソル位置を取得できませんでした。結果を判定していません。");

            var verified = new List<string>();
            foreach (var role in new[] { "Codex", "Claude" })
            {
                EnsureOwnedWindow(handles[role]);
                var fieldValue = ((ValuePattern)Find(windows[role], "入力欄")
                    .GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
                var countName = Find(windows[role], "操作回数").Current.Name;
                var expectedValue = setValue ? $"POC-{role}-VALUE" : $"POC-{role}-BASE";
                var expectedCount = invoke ? 1 : 0;
                if (fieldValue != expectedValue || countName != $"{role}の操作回数: {expectedCount}")
                    return Fail($"{role} の読戻し検証に失敗しました。実測値: {fieldValue}、回数表示: {countName}。期待値: {expectedValue}、{role}の操作回数: {expectedCount}。\n前面変化:\n{string.Join(Environment.NewLine, foregroundEvents)}\nフォーカス変化:\n{string.Join(Environment.NewLine, focusEvents)}");
                verified.Add($"{role}: 入力値={fieldValue}、{countName}");
            }
            var operationEvidence = string.Join(Environment.NewLine, verified);

            EnsureOwnedWindows(handles);
            var foregroundAfter = Native.GetForegroundWindow();
            var foregroundRole = Native.RoleForWindow(handles, foregroundAfter) ?? "試験窓以外";
            if (foregroundRole != "人間")
                return Fail($"試験後に人間用窓が前面ではありません（{foregroundRole}）。\n{operationEvidence}\n人間欄文字数: {humanBeforeLength} → {humanAfterLength}\n前面変化:\n{string.Join(Environment.NewLine, foregroundEvents)}\nフォーカス変化:\n{string.Join(Environment.NewLine, focusEvents)}");
            if (foregroundEvents.Any(item => !item.EndsWith(" 人間", StringComparison.Ordinal)))
                return Fail("試験中に人間用以外の窓が前面になりました。\n" + operationEvidence + $"\n人間欄文字数: {humanBeforeLength} → {humanAfterLength}\n前面変化:\n" + string.Join(Environment.NewLine, foregroundEvents) + "\nフォーカス変化:\n" + string.Join(Environment.NewLine, focusEvents));
            if (focusEvents.Any(item => !item.EndsWith(" 人間欄", StringComparison.Ordinal)))
                return Fail("試験中に人間用入力欄以外へキーボードフォーカスが移りました。\n" + operationEvidence + $"\n人間欄文字数: {humanBeforeLength} → {humanAfterLength}\n前面変化:\n" + string.Join(Environment.NewLine, foregroundEvents) + "\nフォーカス変化:\n" + string.Join(Environment.NewLine, focusEvents));
            if (!humanFocusAfter)
                return Fail("試験後に人間用入力欄のキーボードフォーカスがありません。成功とは判定しません。");
            var result = new List<string>
            {
                $"試験方式: {mode}",
                $"開始時刻: {started:yyyy-MM-dd HH:mm:ss.fff}",
                $"人間窓の前面: 人間 → {foregroundRole}",
                $"人間の入力欄の文字数: {humanBeforeLength} → {humanAfterLength}（内容は記録していません）",
                $"人間の入力欄フォーカス: {(humanFocusBefore ? "あり" : "なし")} → {(humanFocusAfter ? "あり" : "なし")}",
                $"カーソル座標: {(cursorBefore == cursorAfter ? "変化なし" : "変化あり")}",
                "実行中に検出した前面変化:",
                foregroundEvents.IsEmpty ? "なし" : string.Join(Environment.NewLine, foregroundEvents),
                "実行中に検出したフォーカス変化:",
                focusEvents.IsEmpty ? "なし" : string.Join(Environment.NewLine, focusEvents),
                "各対象の入力値と加算結果:"
            };
            result.AddRange(verified);
            result.Add("判定: UIA操作完了後、各値・回数・対象所有プロセスを読み戻し確認し、人間用窓と入力欄のフォーカスが維持されました。");
            return WriteResult(result);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException or ArgumentException)
        {
            return Fail($"必要なUI Automation観測に失敗しました。成功とは判定しません。理由: {ex.Message}");
        }
    }

    private static void Apply(string role, IntPtr handle, bool setValue, bool invoke,
        bool? nativeAutoSetFocus, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        EnsureOwnedWindow(handle);
        if (nativeAutoSetFocus is bool autoSetFocus)
        {
            var action = setValue && invoke ? "both" : setValue ? "set" : "invoke";
            RunAutoSetFocusHelper(action, autoSetFocus, role, handle);
            return;
        }

        var root = AutomationElement.FromHandle(handle);
        if (setValue)
        {
            var field = Find(root, "入力欄");
            ((ValuePattern)field.GetCurrentPattern(ValuePattern.Pattern)).SetValue($"POC-{role}-VALUE");
        }
        if (invoke)
        {
            cancellation.ThrowIfCancellationRequested();
            EnsureOwnedWindow(handle);
            var button = Find(root, "加算ボタン");
            ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }
    }

    private static void RunAutoSetFocusHelper(string action, bool autoSetFocus, string role, IntPtr handle)
    {
        var helperPath = Path.Combine(AppContext.BaseDirectory, "DimensionDesk.Poc.AutoSetFocus.exe");
        if (!File.Exists(helperPath))
            throw new InvalidOperationException("AutoSetFocus比較用の標準UIAヘルパーがありません。");

        var start = new ProcessStartInfo(helperPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(action);
        start.ArgumentList.Add(autoSetFocus ? "true" : "false");
        start.ArgumentList.Add(handle.ToInt64().ToString("X"));
        start.ArgumentList.Add(role);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("AutoSetFocus比較用の標準UIAヘルパーを起動できません。");
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"AutoSetFocusヘルパーが失敗しました。終了コード: {process.ExitCode}。{error}");
    }

    private static bool PumpUntil(Task[] actions, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (actions.Any(action => !action.IsCompleted) && DateTimeOffset.UtcNow < deadline)
        {
            PumpMessages();
            Thread.Sleep(5);
        }
        PumpMessages();
        return actions.All(action => action.IsCompleted);
    }

    private static void PumpFor(TimeSpan duration)
    {
        var deadline = DateTimeOffset.UtcNow + duration;
        while (DateTimeOffset.UtcNow < deadline)
        {
            PumpMessages();
            Thread.Sleep(5);
        }
    }

    private static void PumpMessages()
    {
        while (Native.PeekMessage(out var message, IntPtr.Zero, 0, 0, 1))
        {
            Native.TranslateMessage(ref message);
            Native.DispatchMessage(ref message);
        }
    }

    private static AutomationElement Find(AutomationElement root, string automationId)
    {
        return root.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, automationId))
            ?? throw new InvalidOperationException($"AutomationId={automationId} が見つかりません。");
    }

    private static void EnsureOwnedWindows(Dictionary<string, IntPtr> handles)
    {
        foreach (var handle in handles.Values) EnsureOwnedWindow(handle);
    }

    private static void EnsureOwnedWindow(IntPtr handle)
    {
        if (!IsOwnedWindow(handle)) throw new InvalidOperationException("試験窓が終了したか、所有プロセスが変わりました。");
    }

    private static bool IsOwnedWindow(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(handle, out var processId);
        if (processId == 0) return false;
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return string.Equals(process.MainModule?.FileName, targetExecutablePath ?? Application.ExecutablePath,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static int Fail(string reason) => WriteResult(["判定: 失敗", reason]);

    private static int WriteResult(IEnumerable<string> lines)
    {
        File.WriteAllLines(ResultPath, lines, new UTF8Encoding(false));
        return lines.FirstOrDefault()?.StartsWith("判定: 失敗", StringComparison.Ordinal) == true ? 1 : 0;
    }
}

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)] internal struct Message
    {
        public IntPtr Window;
        public uint Id;
        public IntPtr WParam, LParam;
        public uint Time;
        public int X, Y;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate void WinEventProc(
        IntPtr hook, uint eventType, IntPtr hwnd, int objectId, int childId, uint eventThread, uint eventTime);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] internal static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] internal static extern bool PeekMessage(out Message message, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] internal static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] internal static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module,
        WinEventProc callback, uint processId, uint threadId, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }

    internal static List<IntPtr> FindWindowsByTitle(string title)
    {
        var result = new List<IntPtr>();
        EnumWindows((handle, _) =>
        {
            if (GetWindowTitle(handle) == title) result.Add(handle);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    internal static string GetWindowTitle(IntPtr handle)
    {
        var text = new StringBuilder(256);
        GetWindowText(handle, text, text.Capacity);
        return text.ToString();
    }

    internal static bool TryCursorPosition(out (int X, int Y) position)
    {
        if (!GetCursorPos(out var point))
        {
            position = default;
            return false;
        }
        position = (point.X, point.Y);
        return true;
    }

    internal static string? RoleForWindow(Dictionary<string, IntPtr> handles, IntPtr hwnd)
    {
        var exact = handles.FirstOrDefault(entry => entry.Value == hwnd).Key;
        if (exact is not null) return exact;
        GetWindowThreadProcessId(hwnd, out var processId);
        return handles.FirstOrDefault(entry => GetProcessId(entry.Value) == processId).Key;
    }

    private static uint GetProcessId(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var processId);
        return processId;
    }

    internal sealed class ForegroundHook : IDisposable
    {
        private readonly WinEventProc callback;
        private readonly IntPtr hook;
        private readonly IntPtr focusHook;

        internal ForegroundHook(Dictionary<string, IntPtr> handles, Dictionary<IntPtr, string> focusTargets,
            ConcurrentQueue<string> foregroundEvents, ConcurrentQueue<string> focusEvents)
        {
            callback = (_, eventType, hwnd, _, _, _, _) =>
            {
                if (eventType == 3)
                {
                    var role = RoleForWindow(handles, hwnd) ?? "試験窓以外";
                    foregroundEvents.Enqueue($"{DateTimeOffset.Now:HH:mm:ss.fff} {role}");
                }
                else if (eventType == 0x8005)
                {
                    var focusTarget = focusTargets.GetValueOrDefault(hwnd);
                    if (focusTarget is null)
                        focusTarget = RoleForWindow(handles, hwnd) is { } role ? $"{role}内の別要素" : "試験窓以外";
                    focusEvents.Enqueue($"{DateTimeOffset.Now:HH:mm:ss.fff} {focusTarget}");
                }
            };
            hook = SetWinEventHook(3, 3, IntPtr.Zero, callback, 0, 0, 0);
            if (hook == IntPtr.Zero) throw new InvalidOperationException("前面変化イベントを購読できません。");
            focusHook = SetWinEventHook(0x8005, 0x8005, IntPtr.Zero, callback, 0, 0, 0);
            if (focusHook == IntPtr.Zero)
            {
                UnhookWinEvent(hook);
                throw new InvalidOperationException("フォーカス変化イベントを購読できません。");
            }
        }

        public void Dispose()
        {
            UnhookWinEvent(focusHook);
            UnhookWinEvent(hook);
        }
    }
}
