using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

internal static partial class Program
{
    private static Point FirstCandidate(Control editor)
    {
        if (!GetWindowRect(CandidateWindow(), out var bounds)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        // The first horizontal candidate is just inside the left padding, beside its selection label.
        return new Point(bounds.Left + 30 * editor.DeviceDpi / 96, (bounds.Top + bounds.Bottom) / 2);
    }

    private static async Task<string> PredictionMenu(RichTextBox editor, string? command)
    {
        var thread = GetCurrentThreadId();
        nint panel = CandidateWindow();
        var text = editor.Text;
        var caret = editor.SelectionStart;
        var point = FirstCandidate(editor);
        Cursor.Position = point;
        await Task.Delay(450); // Wait past the pointer watcher's approach timeout.
        ClickAt(point, panel, right: true);

        // TrackPopupMenuEx runs a modal loop on the editor thread. Inspect and
        // click only its own popup from a worker so failures cannot trap the test.
        var word = await Task.Run(async () =>
        {
            try
            {
                nint popup = 0;
                for (int i = 0; i < (command == null ? 10 : 60) && popup == 0; i++)
                {
                    await Task.Delay(40);
                    EnumThreadWindows(thread, (hwnd, _) =>
                    {
                        var name = new StringBuilder(64);
                        if (IsWindowVisible(hwnd) && GetClassName(hwnd, name, name.Capacity) > 0 && name.ToString() == "#32768")
                            popup = hwnd;
                        return popup == 0;
                    }, 0);
                }
                if (command == null)
                {
                    if (popup != 0) throw new InvalidOperationException("Ordinary spelling candidates showed a prediction menu.");
                    return "";
                }
                var info = new MenuBarInfo { Size = Marshal.SizeOf<MenuBarInfo>() };
                if (popup == 0 || !GetMenuBarInfo(popup, -4, 0, ref info) || info.Menu == 0)
                    throw new InvalidOperationException("No prediction menu on the isolated editor thread.");
                string Title(uint index)
                {
                    var title = new StringBuilder(128);
                    GetMenuString(info.Menu, index, title, title.Capacity, 0x400); // MF_BYPOSITION
                    return title.ToString();
                }
                string title = Title(0);
                if (title.Length == 0 || Title(2) != "置顶" || Title(3) != "上移一位" ||
                    Title(4) != "下移一位" ||
                    Title(6) != (command is "屏蔽此候选" or "撤销最近调整" ? "屏蔽此候选" : "删除此联想"))
                    throw new InvalidOperationException("Unexpected prediction menu contents.");
                uint item = command switch { "下移一位" => 4u, "撤销最近调整" => 7u, _ => 6u };
                if (Title(item) != command || !GetMenuItemRect(0, info.Menu, item, out var rect))
                    throw new InvalidOperationException($"Missing prediction action {command}.");
                var target = new Point((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
                Cursor.Position = target;
                await Task.Delay(500);
                ClickAt(target, popup);
                return title;
            }
            catch
            {
                SendMessageTimeout(panel, 0x1f, 0, 0, 2, 500, out _); // WM_CANCELMODE
                throw;
            }
        });
        await Task.Delay(400);
        if (!editor.Focused || editor.Text != text || editor.SelectionStart != caret || !CandidateWindowVisible())
            throw new InvalidOperationException($"Right-click action {command} changed the document, caret or focus.");
        return word;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MenuBarInfo
    {
        public int Size;
        public WindowBounds Bounds;
        public nint Menu, Submenu;
        public uint Flags;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder name, int count);
    [DllImport("user32.dll")]
    private static extern bool GetMenuBarInfo(nint window, int objectId, int item, ref MenuBarInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMenuString(nint menu, uint id, StringBuilder text, int count, uint flags);
    [DllImport("user32.dll")]
    private static extern bool GetMenuItemRect(nint window, nint menu, uint item, out WindowBounds bounds);
}
