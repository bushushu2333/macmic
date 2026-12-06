// Bare right Ctrl taps for Windows. Key contents are never retained or logged.
// The hook passes every key event through, including normal Ctrl chords.
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

internal sealed class RightCtrlGesture
{
    internal const int RightCtrl = 0xA3;
    private int candidate;
    private long pressedAt;
    private bool eligible;
    private readonly bool[] held = new bool[256];

    internal static bool IsTriggerKey(int key) { return key == RightCtrl; }
    internal bool HasCandidate { get { return candidate != 0; } }
    internal void Interrupt() { eligible = false; }
    internal void Reset()
    {
        candidate = 0;
        eligible = false;
        Array.Clear(held, 0, held.Length);
    }

    // otherHeld is sampled for other keys only: Windows has not yet updated the
    // asynchronous state of the key currently being delivered to a low-level hook.
    internal bool Key(int key, bool down, bool injected, bool otherHeld, long now)
    {
        if (key < 0 || key >= held.Length) { Interrupt(); return false; }
        if (injected) { Interrupt(); return false; }
        bool repeat = down && held[key];
        held[key] = down;
        if (!IsTriggerKey(key)) { if (down) Interrupt(); return false; }
        if (down)
        {
            if (candidate != 0 || repeat) { Interrupt(); return false; }
            candidate = key;
            pressedAt = now;
            eligible = !otherHeld;
            for (int i = 0; i < held.Length; i++)
                if (i != key && held[i]) eligible = false;
            return false;
        }
        if (candidate != key) { Interrupt(); return false; }
        bool trigger = eligible && !otherHeld && now >= pressedAt && now - pressedAt < 800;
        candidate = 0;
        eligible = false;
        return trigger;
    }
}

internal static class RightCtrlTap
{
    private const int KeyboardHook = 13, MouseHook = 14;
    private const int KeyDown = 0x100, KeyUp = 0x101, SysKeyDown = 0x104, SysKeyUp = 0x105;
    private const uint Injected = 0x10, LowerIntegrityInjected = 0x02;
    private static readonly RightCtrlGesture Gesture = new RightCtrlGesture();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly ConcurrentQueue<string> Output = new ConcurrentQueue<string>();
    private static readonly AutoResetEvent OutputReady = new AutoResetEvent(false);
    private static readonly HookProc KeyboardCallback = OnKeyboard;
    private static readonly HookProc MouseCallback = OnMouse;
    private static IntPtr keyboard, mouse, pressedWindow;
    private static volatile bool stopping;
    private static int queuedOutput;
    private static Process parent;
    private static LiveInput liveInput;
    private static long lastHeartbeat;

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardData
    {
        internal uint key, scan, flags, time;
        internal UIntPtr extra;
    }
    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int kind, HookProc callback, IntPtr module, uint thread);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);

    private static void Emit(string line)
    {
        // Never block the hook thread on a paused/crashed Electron stdout reader.
        if (Interlocked.Increment(ref queuedOutput) > 32)
        {
            Interlocked.Decrement(ref queuedOutput);
            return;
        }
        Output.Enqueue(line);
        OutputReady.Set();
    }

    private static void WriteOutput()
    {
        try
        {
            while (!stopping || !Output.IsEmpty)
            {
                OutputReady.WaitOne(1000);
                string line;
                while (Output.TryDequeue(out line))
                {
                    Interlocked.Decrement(ref queuedOutput);
                    Console.Out.WriteLine(line);
                    Console.Out.Flush();
                }
            }
        }
        catch { Environment.Exit(0); } // Parent's pipe is closed; do not remain resident.
    }

    private static bool OtherKeyHeld(int triggerKey)
    {
        for (int key = 1; key < 256; key++)
        {
            if (key == triggerKey || key == 0x11) continue; // generic VK_CONTROL aliases the current Ctrl
            if ((GetAsyncKeyState(key) & 0x8000) != 0) return true;
        }
        return false;
    }

    private static IntPtr OnKeyboard(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0)
        {
            int kind = message.ToInt32();
            bool down = kind == KeyDown || kind == SysKeyDown;
            if (down || kind == KeyUp || kind == SysKeyUp)
            {
                KeyboardData info = (KeyboardData)Marshal.PtrToStructure(data, typeof(KeyboardData));
                int key = (int)info.key;
                if (key == 0x11) key = (info.flags & 1) != 0 ? RightCtrlGesture.RightCtrl : 0xA2;
                bool injected = (info.flags & (Injected | LowerIntegrityInjected)) != 0;
                bool triggerKey = RightCtrlGesture.IsTriggerKey(key);
                if (down && !injected && !triggerKey && liveInput != null) liveInput.Interrupt();
                if (triggerKey && down && !Gesture.HasCandidate) pressedWindow = GetForegroundWindow();
                if (Gesture.HasCandidate && pressedWindow != GetForegroundWindow()) Gesture.Interrupt();
                bool otherHeld = triggerKey && OtherKeyHeld(key);
                if (Gesture.Key(key, down, injected, otherHeld, Clock.ElapsedMilliseconds))
                    Emit("{\"type\":\"trigger\"}");
            }
        }
        return CallNextHookEx(keyboard, code, message, data);
    }

    private static IntPtr OnMouse(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0)
        {
            int kind = message.ToInt32();
            if (kind == 0x201 || kind == 0x204 || kind == 0x207 || kind == 0x20B ||
                kind == 0x20A || kind == 0x20E)
            {
                Gesture.Interrupt();
                if (liveInput != null) liveInput.Click(data);
            }
        }
        return CallNextHookEx(mouse, code, message, data);
    }

    private static bool InstallHooks()
    {
        IntPtr module = GetModuleHandle(null);
        IntPtr nextKeyboard = SetWindowsHookEx(KeyboardHook, KeyboardCallback, module, 0);
        int keyboardError = nextKeyboard == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        IntPtr nextMouse = SetWindowsHookEx(MouseHook, MouseCallback, module, 0);
        int mouseError = nextMouse == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        if (nextKeyboard == IntPtr.Zero || nextMouse == IntPtr.Zero)
        {
            Console.Error.WriteLine("Could not install Windows input hooks: " + keyboardError + ", " + mouseError);
            if (nextKeyboard != IntPtr.Zero) UnhookWindowsHookEx(nextKeyboard);
            if (nextMouse != IntPtr.Zero) UnhookWindowsHookEx(nextMouse);
            return false;
        }
        IntPtr previousKeyboard = keyboard, previousMouse = mouse;
        keyboard = nextKeyboard; mouse = nextMouse;
        if (previousKeyboard != IntPtr.Zero) UnhookWindowsHookEx(previousKeyboard);
        if (previousMouse != IntPtr.Zero) UnhookWindowsHookEx(previousMouse);
        Gesture.Reset();
        return true;
    }

    private static bool ParentAlive()
    {
        try { return parent != null && !parent.HasExited; }
        catch { return false; }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--self-test") return SelfTest();
        int parentId;
        if (args.Length != 2 || args[0] != "--parent-pid" || !Int32.TryParse(args[1], out parentId) || parentId <= 0)
            return 2;
        try { parent = Process.GetProcessById(parentId); }
        catch (ArgumentException) { Console.Error.WriteLine("Shortcut parent process not found"); return 2; }
        Thread writer = new Thread(WriteOutput); writer.IsBackground = true; writer.Start();
        bool ready = ParentAlive() && InstallHooks();
        if (ready) liveInput = new LiveInput(parentId, Emit);
        Emit(ready ? "{\"type\":\"status\",\"ready\":true,\"liveInput\":true}" : "{\"type\":\"status\",\"ready\":false}");
        if (!ready) { stopping = true; OutputReady.Set(); writer.Join(1000); return 2; }
        using (System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer())
        {
            timer.Interval = 1000;
            timer.Tick += delegate
            {
                if (!ParentAlive()) { Application.ExitThread(); return; }
                long now = Clock.ElapsedMilliseconds;
                if (now - lastHeartbeat < 5000) return;
                lastHeartbeat = now;
                // Windows can silently remove timed-out LL hooks. Reinstall only
                // between gestures; keep all hook callbacks free of pipe/file IO.
                bool ctrlHeld = (GetAsyncKeyState(RightCtrlGesture.RightCtrl) & 0x8000) != 0;
                bool healthy = ctrlHeld ? keyboard != IntPtr.Zero && mouse != IntPtr.Zero : InstallHooks();
                Emit(healthy ? "{\"type\":\"status\",\"ready\":true,\"liveInput\":true}" : "{\"type\":\"status\",\"ready\":false}");
                if (!healthy) Application.ExitThread();
            };
            timer.Start();
            Application.Run();
        }
        UnhookWindowsHookEx(keyboard); UnhookWindowsHookEx(mouse);
        liveInput.Dispose();
        parent.Dispose();
        stopping = true; OutputReady.Set(); writer.Join(1000);
        return 0;
    }

    private static void Check(bool value, string name)
    {
        if (!value) throw new Exception("FAILED: " + name);
    }

    private static int SelfTest()
    {
        try
        {
            foreach (int ctrl in new int[] { RightCtrlGesture.RightCtrl })
            {
                RightCtrlGesture g = new RightCtrlGesture();
                Check(!g.Key(ctrl, true, false, false, 10), "press does not trigger");
                Check(g.Key(ctrl, false, false, false, 120), "bare right Ctrl triggers on release");
                Check(!g.Key(ctrl, false, false, false, 130), "duplicate release");
                g.Key(ctrl, true, false, false, 200);
                g.Key(ctrl, true, false, false, 220);
                Check(!g.Key(ctrl, false, false, false, 300), "key repeat");
                foreach (int other in new int[] { 0x09, 0x73, 0xA2, 0xA0, 0x5B, 0x41, 0xA4, 0xA5 })
                {
                    g.Reset(); g.Key(ctrl, true, false, false, 0);
                    g.Key(other, true, false, true, 20); g.Key(other, false, false, true, 30);
                    Check(!g.Key(ctrl, false, false, false, 40), "Ctrl chord");
                    g.Reset(); g.Key(other, true, false, false, 0);
                    g.Key(ctrl, true, false, true, 20); g.Key(other, false, false, true, 30);
                    Check(!g.Key(ctrl, false, false, false, 40), "pre-held key");
                }
                g.Reset(); g.Key(ctrl, true, false, false, 0);
                Check(!g.Key(ctrl, false, false, false, 800), "long hold");
                g.Reset(); g.Key(ctrl, true, false, false, 0); g.Interrupt();
                Check(!g.Key(ctrl, false, false, false, 100), "mouse/focus interruption");
                g.Reset(); g.Key(ctrl, true, true, false, 0);
                Check(!g.Key(ctrl, false, true, false, 100), "synthetic Ctrl never triggers");
                g.Reset(); g.Key(ctrl, true, false, false, 0); g.Key(0x41, true, true, false, 20);
                Check(!g.Key(ctrl, false, false, false, 100), "injected intervening key");
                g.Reset(); g.Key(ctrl, true, false, false, 100);
                Check(!g.Key(ctrl, false, false, false, 50), "clock rollback");
                g.Reset(); g.Key(ctrl, true, false, false, 0); g.Reset();
                Check(!g.Key(ctrl, false, false, false, 100), "wake/reset release");
                g.Reset(); g.Key(ctrl, true, false, false, 0);
                Check(!g.Key(ctrl, false, false, true, 100), "held key on release");
            }
            foreach (int other in new int[] { 0xA2, 0xA4, 0xA5 })
            {
                RightCtrlGesture gesture = new RightCtrlGesture();
                Check(!gesture.Key(other, true, false, false, 0), "other press");
                Check(!gesture.Key(other, false, false, false, 80), "left Ctrl and both Alt keys are ignored");
            }
            Console.WriteLine("PASS: right Ctrl tap; Ctrl chords, repeats, holds, interrupted and injected input; no Alt trigger.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
    }
}
