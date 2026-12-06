// macmic modifications Copyright 2026 bushushu2333. See NOTICE and LICENSE.
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

internal sealed class LiveInput : IDisposable
{
    private readonly Control dispatcher = new Control();
    private readonly int appId;
    private readonly Action<string> reply;
    private string session;
    private IntPtr foreground;
    private IntPtr focus;
    private bool interrupted;

    internal LiveInput(int appId, Action<string> reply)
    {
        this.appId = appId;
        this.reply = reply;
        if (dispatcher.Handle == IntPtr.Zero) throw new InvalidOperationException("Cannot create the input dispatcher");
        Thread reader = new Thread(ReadRequests) { IsBackground = true };
        reader.Start();
    }

    private void ReadRequests()
    {
        try
        {
            string line;
            while ((line = Console.ReadLine()) != null)
            {
                if (line.Length > 120) continue;
                string request = line;
                dispatcher.BeginInvoke(new Action(() => Handle(request)));
            }
        }
        catch (InvalidOperationException) { } // App exited while a request was in flight.
        catch (System.IO.IOException) { }
    }

    private void Handle(string line)
    {
        string[] args = line.Split(new[] { ' ' }, 3);
        int number;
        if (args.Length != 3 || !Int32.TryParse(args[0], out number)) return;
        int count = 0;
        if (args[1] == "open")
        {
            foreground = GetForegroundWindow();
            focus = GetFocus(foreground);
            uint processId;
            GetWindowThreadProcessId(foreground, out processId);
            interrupted = foreground == IntPtr.Zero || focus == IntPtr.Zero || processId == appId;
            session = args[2];
            count = interrupted ? 0 : 1;
        }
        else if (session == args[2])
        {
            if (args[1] == "close") session = null;
            else if (args[1] == "target" && TargetStillFocused())
            {
                reply("{\"type\":\"input\",\"request\":" + number + ",\"target\":\"" + foreground.ToInt64() + ":" + focus.ToInt64() + "\"}");
                return;
            }
        }
        reply("{\"type\":\"input\",\"request\":" + number + ",\"count\":" + count + "}");
    }

    internal void Interrupt() { if (session != null) interrupted = true; }

    internal void Click(IntPtr location)
    {
        if (session == null) return;
        MouseData mouse = (MouseData)Marshal.PtrToStructure(location, typeof(MouseData));
        uint processId;
        GetWindowThreadProcessId(WindowFromPoint(mouse.position), out processId);
        // The overlay has non-focusable cancel and finish buttons.
        if (processId != appId) interrupted = true;
    }

    private bool TargetStillFocused()
    {
        if (interrupted || GetForegroundWindow() != foreground || GetFocus(foreground) != focus)
        {
            interrupted = true;
            return false;
        }
        foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C })
            if ((GetAsyncKeyState(key) & 0x8000) != 0) return false;
        return true;
    }

    private static IntPtr GetFocus(IntPtr window)
    {
        uint processId;
        uint thread = GetWindowThreadProcessId(window, out processId);
        if (thread == 0) return IntPtr.Zero;
        ThreadInfo info = new ThreadInfo { size = (uint)Marshal.SizeOf(typeof(ThreadInfo)) };
        return GetGUIThreadInfo(thread, ref info) ? info.focus : IntPtr.Zero;
    }

    public void Dispose() { dispatcher.Dispose(); }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int x, y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseData
    {
        public Point position;
        public uint mouseData, flags, time;
        public UIntPtr extraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadInfo
    {
        public uint size, flags;
        public IntPtr active, focus, capture, menuOwner, moveSize, caret;
        public int left, top, right, bottom;
    }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref ThreadInfo info);
}
