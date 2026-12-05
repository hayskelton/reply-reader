using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

// This driver runs only on the disposable Windows desktop. The reader binary is unmodified.
internal static class CloudToolbar
{
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Enumerator callback, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    private delegate bool Enumerator(IntPtr window, IntPtr parameter);
    [StructLayout(LayoutKind.Sequential)] private struct Point { internal int X, Y; }

    private static bool FixtureWindow(IntPtr window, string title)
    {
        var label = new StringBuilder(512);
        if (GetWindowText(window, label, label.Capacity) == 0 ||
            !label.ToString().StartsWith(title, StringComparison.Ordinal)) return false;
        int pid;
        GetWindowThreadProcessId(window, out pid);
        try { using (var process = Process.GetProcessById(pid)) return process.ProcessName == "chrome"; }
        catch (ArgumentException) { return false; }
    }

    private static AutomationElement Named(AutomationElement tile, string name)
    {
        return tile.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.NameProperty, name));
    }

    private static void AssertNoTooltip(int readerPid, string interaction)
    {
        // Poll throughout the dwell so that an automatic dismissal cannot hide a regression.
        var dwell = Stopwatch.StartNew();
        do
        {
            bool visible = false;
            EnumWindows((window, unused) => {
                int pid;
                GetWindowThreadProcessId(window, out pid);
                if (pid != readerPid || !IsWindowVisible(window)) return true;
                var name = new StringBuilder(256);
                GetClassName(window, name, name.Capacity);
                visible = name.ToString().IndexOf("tooltips_class32", StringComparison.OrdinalIgnoreCase) >= 0;
                return !visible;
            }, IntPtr.Zero);
            if (visible) throw new InvalidOperationException("The tile opened a tooltip on " + interaction + ".");
            Thread.Sleep(40);
        } while (dwell.ElapsedMilliseconds < 1800);
        Console.WriteLine("No floating tooltip during " + interaction + ".");
    }

    private static void KeyboardFocus(Process reader, AutomationElement tile)
    {
        // The tile normally leaves Chrome focused. Explicitly focus it on the disposable
        // desktop for this accessibility check, after the real browser read has finished.
        var read = Named(tile, "Read") ?? Named(tile, "Read the latest reply");
        if (read == null) throw new InvalidOperationException("Cannot focus the tile Read button.");
        // Activating the previously non-activating window and focusing its child are
        // separate OS transitions. The first SetFocus can be overtaken by form activation.
        var deadline = Stopwatch.StartNew();
        long nextFocusAttempt = 0;
        for (;;)
        {
            var focused = AutomationElement.FocusedElement;
            if (focused != null && GetForegroundWindow() == reader.MainWindowHandle && Automation.Compare(focused, read)) break;
            if (deadline.ElapsedMilliseconds >= 4500) throw new TimeoutException("Keyboard focus did not reach the tile Read button.");
            if (deadline.ElapsedMilliseconds >= nextFocusAttempt)
            {
                SetForegroundWindow(reader.MainWindowHandle);
                read.SetFocus();
                nextFocusAttempt = deadline.ElapsedMilliseconds + 400;
            }
            Thread.Sleep(40);
        }
        keybd_event(9, 0, 0, UIntPtr.Zero);
        keybd_event(9, 0, 2, UIntPtr.Zero);
        deadline.Restart();
        AutomationElement next;
        for (;;)
        {
            next = AutomationElement.FocusedElement;
            if (next != null && next.Current.ProcessId == reader.Id && next.Current.ControlType == ControlType.Button &&
                !Automation.Compare(next, read)) break;
            if (deadline.ElapsedMilliseconds >= 3000) throw new TimeoutException("Tab did not move focus to another tile button.");
            Thread.Sleep(40);
        }
        AssertNoTooltip(reader.Id, "keyboard focus on " + next.Current.Name);
        if (!Automation.Compare(AutomationElement.FocusedElement, next))
            throw new InvalidOperationException("The button lost keyboard focus during the tooltip check.");
    }

    public static int Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted") return 2;
        try
        {
            SetProcessDPIAware();
            string operation = args[0], title = args[2];
            if (operation != "front" && operation != "click" && operation != "keyboard")
                throw new ArgumentException("Unknown operation.");
            using (var reader = Process.GetProcessById(int.Parse(args[1])))
            {
                var watch = Stopwatch.StartNew();
                string waiting = "the foreground fixture";
                while (watch.Elapsed.TotalSeconds < 25)
                {
                    reader.Refresh();
                    if (reader.HasExited) throw new InvalidOperationException("The resident exited.");
                    if (!FixtureWindow(GetForegroundWindow(), title))
                    {
                        EnumWindows((window, unused) => {
                            if (!FixtureWindow(window, title)) return true;
                            SetForegroundWindow(window);
                            return false;
                        }, IntPtr.Zero);
                    }
                    else if (operation == "front")
                    {
                        Console.WriteLine("Windows foreground belongs to the fixture's chrome.exe.");
                        return 0;
                    }
                    else if (reader.MainWindowHandle != IntPtr.Zero)
                    {
                        var tile = AutomationElement.FromHandle(reader.MainWindowHandle);
                        if (tile.Current.Name != "Reply Reader Tile") throw new InvalidOperationException("Wrong resident window.");
                        if (operation == "keyboard")
                        {
                            KeyboardFocus(reader, tile);
                            return 0;
                        }
                        waiting = "the tile's displayed readiness label: " + args[3];
                        if (Named(tile, "Ready · " + args[3]) != null)
                        {
                            var read = Named(tile, "Read") ?? Named(tile, "Read the latest reply");
                            if (read == null || !read.Current.IsEnabled) throw new InvalidOperationException("Read button unavailable.");
                            var box = read.Current.BoundingRectangle;
                            if (box.IsEmpty) throw new InvalidOperationException("Read has no screen position.");
                            var point = new Point { X = (int)(box.Left + box.Width / 2), Y = (int)(box.Top + box.Height / 2) };
                            if (GetAncestor(WindowFromPoint(point), 2) != reader.MainWindowHandle)
                                throw new InvalidOperationException("The Read button is covered on the disposable desktop.");
                            if (!SetCursorPos(point.X, point.Y)) throw new InvalidOperationException("No input desktop.");
                            AssertNoTooltip(reader.Id, "mouse hover on Read");
                            mouse_event(2, 0, 0, 0, UIntPtr.Zero);
                            mouse_event(4, 0, 0, 0, UIntPtr.Zero);
                            Thread.Sleep(80);
                            if (!FixtureWindow(GetForegroundWindow(), title))
                                throw new InvalidOperationException("The real tile click took focus from Chrome.");
                            Console.WriteLine("Tile displayed " + args[3] + "; clicked its Read button with Chrome in front.");
                            return 0;
                        }
                    }
                    Thread.Sleep(150);
                }
                throw new TimeoutException("Timed out waiting for " + waiting + ".");
            }
        }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
    }
}
