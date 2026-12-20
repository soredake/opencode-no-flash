// OpenCodeShim.exe: transparent wrapper around the real opencode binary.
//
// This workaround fixes https://github.com/anomalyco/opencode/issues/52266
//
// Installed as %LOCALAPPDATA%\Programs\opencode-no-flash\opencode.exe (first
// on the user PATH) and in front of the desktop app's bundled opencode-cli.exe.
// The real binary stays untouched (renamed to opencode-cli.real.exe for the
// desktop app). WinGet updates do not touch the stable PATH shim folder.
//
// - "serve --service": give the service a windowless console, start the real
//   binary, and stay alive as its parent while it runs.
// - "service start" / "service restart": stop through the real CLI (restart
//   only) and start the service with a windowless console.
// - interactive commands (empty args, "tui", "run"): make sure the hidden
//   service is already running before starting the real CLI, so the CLI
//   reuses it instead of spawning a console-less service itself.
// - everything else: forward to the real binary with the same stdio and exit
//   code.
//
// The real binary path is read from "<this exe>.target" when present (desktop
// shim). The stable PATH shim has no target file; it resolves the current
// WinGet link, or the newest WinGet package binary, on every start.
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

static class OpenCodeShim
{
    const uint DETACHED_PROCESS = 0x00000008;
    const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
    const uint STARTF_USESTDHANDLES = 0x00000100;
    const int STD_INPUT_HANDLE = -10;
    const int STD_OUTPUT_HANDLE = -11;
    const int STD_ERROR_HANDLE = -12;
    const int GENERIC_READ = unchecked((int)0x80000000);
    const int GENERIC_WRITE = 0x40000000;
    const uint FILE_SHARE_READ = 1;
    const uint FILE_SHARE_WRITE = 2;
    const uint OPEN_EXISTING = 3;
    const int SW_HIDE = 0;
    const int HANDLE_FLAG_INHERIT = 1;

    [StructLayout(LayoutKind.Sequential)]
    struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ALLOC_CONSOLE_OPTIONS
    {
        public int mode;
        public int useShowWindow;
        public short showWindow;
        public short pad;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars;
        public int dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll")]
    static extern int AllocConsoleWithOptions(ref ALLOC_CONSOLE_OPTIONS options, IntPtr result);

    [DllImport("kernel32.dll")]
    static extern bool AllocConsole();

    [DllImport("kernel32.dll")]
    static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("kernel32.dll")]
    static extern uint GetConsoleProcessList(uint[] list, uint count);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll")]
    static extern bool SetHandleInformation(IntPtr handle, int mask, int flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFileW(
        string name, int access, uint share, ref SECURITY_ATTRIBUTES sa, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(
        string lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    static extern bool GetExitCodeProcess(IntPtr handle, out uint exitCode);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    static extern IntPtr OpenForFinalPath(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandleW(IntPtr file, StringBuilder path, uint length, uint flags);

    static void Debug(string message)
    {
        string file = Environment.GetEnvironmentVariable("OPENCODE_NO_FLASH_DEBUG");
        if (string.IsNullOrEmpty(file)) return;
        try { File.AppendAllText(file, DateTime.UtcNow.ToString("o") + " [" + Process.GetCurrentProcess().Id + "] " + message + "\r\n"); } catch { }
    }

    static string ExePath()
    {
        return Process.GetCurrentProcess().MainModule.FileName;
    }

    static string FinalPath(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        IntPtr h = OpenForFinalPath(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (!IsValidHandle(h)) return Path.GetFullPath(path);
        try
        {
            var sb = new StringBuilder(512);
            uint len = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
            if (len >= sb.Capacity)
            {
                sb = new StringBuilder((int)len + 1);
                len = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
            }
            if (len > 0 && len < sb.Capacity)
            {
                string result = sb.ToString();
                if (result.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) result = @"\\" + result.Substring(8);
                else if (result.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase)) result = result.Substring(4);
                return result;
            }
        }
        finally { CloseHandle(h); }
        return Path.GetFullPath(path);
    }

    static bool SamePath(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        try
        {
            string pa = Path.GetFullPath(a).TrimEnd('\\', '/');
            string pb = Path.GetFullPath(b).TrimEnd('\\', '/');
            return string.Equals(pa, pb, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    static bool SameFileSize(string a, string b)
    {
        try { return new FileInfo(a).Length == new FileInfo(b).Length; } catch { return false; }
    }

    static string ReadSidecarTarget(string config, string self)
    {
        try
        {
            string target = File.ReadAllText(config).Trim();
            if (target.Length == 0) return null;
            if (!Path.IsPathRooted(target))
                target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self), target));
            return File.Exists(target) ? target : null;
        }
        catch { return null; }
    }

    static string FindNewestWingetPackageExe(string localAppData)
    {
        string packages = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
        try
        {
            if (!Directory.Exists(packages)) return null;
            string best = null;
            DateTime bestTime = DateTime.MinValue;
            foreach (string dir in Directory.GetDirectories(packages, "Anomaly.OpenCode_*"))
            {
                string exe = Path.Combine(dir, "opencode.exe");
                if (!File.Exists(exe)) continue;
                DateTime stamp;
                try { stamp = File.GetLastWriteTimeUtc(exe); } catch { stamp = DateTime.MinValue; }
                if (best == null || stamp > bestTime || (stamp == bestTime && string.Compare(exe, best, StringComparison.OrdinalIgnoreCase) > 0))
                {
                    best = exe;
                    bestTime = stamp;
                }
            }
            return best;
        }
        catch { return null; }
    }

    static string ResolveTarget()
    {
        string self = ExePath();
        string selfFinal = FinalPath(self) ?? self;

        // Desktop shim (or an explicit override): use the sidecar target file.
        string sidecarConfig = self + ".target";
        if (File.Exists(sidecarConfig))
        {
            string sidecar = ReadSidecarTarget(sidecarConfig, self);
            if (sidecar == null)
            {
                Debug("sidecar target missing for " + self);
                return null;
            }
            string sidecarFinal = FinalPath(sidecar) ?? sidecar;
            if (SamePath(sidecarFinal, selfFinal))
            {
                Debug("sidecar target points to self for " + self);
                return null;
            }
            Debug("target from sidecar " + self + " -> " + sidecar);
            return sidecar;
        }

        // Stable PATH shim: follow the WinGet link, or find the newest package.
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            string link = Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "opencode.exe");
            string linkFinal = FinalPath(link);
            if (linkFinal != null && File.Exists(linkFinal) && !SamePath(linkFinal, selfFinal))
            {
                bool linkIsRegular = SamePath(linkFinal, link);
                bool linkIsShimCopy = linkIsRegular && (File.Exists(link + ".target") || SameFileSize(linkFinal, self));
                if (!linkIsShimCopy)
                {
                    Debug("target from WinGet link " + link + " -> " + linkFinal);
                    return linkFinal;
                }
            }
            string packageExe = FindNewestWingetPackageExe(localAppData);
            if (packageExe != null && !SamePath(packageExe, selfFinal))
            {
                Debug("target from WinGet package " + packageExe);
                return packageExe;
            }
        }

        Debug("target missing for " + self);
        return null;
    }

    static bool HasConsole()
    {
        var list = new uint[1];
        return GetConsoleProcessList(list, 1) > 0;
    }

    static bool AttachHiddenConsole()
    {
        if (HasConsole()) return true;
        try
        {
            var options = new ALLOC_CONSOLE_OPTIONS();
            options.mode = 2; // ALLOC_CONSOLE_MODE_NO_WINDOW (Windows 11 24H2+)
            if (AllocConsoleWithOptions(ref options, IntPtr.Zero) == 0) return true;
        }
        catch (EntryPointNotFoundException) { }
        if (!AllocConsole()) return false;
        IntPtr hwnd = GetConsoleWindow();
        if (hwnd != IntPtr.Zero) ShowWindow(hwnd, SW_HIDE);
        return true;
    }

    static string Quote(string value)
    {
        if (value.Length > 0 && value.IndexOfAny(new char[] { ' ', '\t', '"' }) < 0) return value;
        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }

    static bool IsValidHandle(IntPtr handle)
    {
        return handle != IntPtr.Zero && handle != new IntPtr(-1);
    }

    static void CloseIfValid(IntPtr handle)
    {
        if (IsValidHandle(handle)) CloseHandle(handle);
    }

    static IntPtr OpenNul(bool write)
    {
        var sa = new SECURITY_ATTRIBUTES();
        sa.nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES));
        sa.bInheritHandle = true;
        int access = write ? GENERIC_WRITE : GENERIC_READ;
        return CreateFileW("NUL", access, FILE_SHARE_READ | FILE_SHARE_WRITE, ref sa, OPEN_EXISTING, 0, IntPtr.Zero);
    }

    static PROCESS_INFORMATION? SpawnProcess(string exe, string[] args, bool forwardStdHandles, IntPtr stdIn, IntPtr stdOut, IntPtr stdErr, uint flags, bool inheritHandles)
    {
        var command = new StringBuilder(Quote(exe));
        foreach (string arg in args)
        {
            command.Append(' ');
            command.Append(Quote(arg));
        }
        var si = new STARTUPINFO();
        si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
        if (forwardStdHandles)
        {
            si.dwFlags = unchecked((int)STARTF_USESTDHANDLES);
            si.hStdInput = stdIn;
            si.hStdOutput = stdOut;
            si.hStdError = stdErr;
        }
        PROCESS_INFORMATION pi;
        bool ok = CreateProcessW(exe, command, IntPtr.Zero, IntPtr.Zero, inheritHandles, flags, IntPtr.Zero, null, ref si, out pi);
        if (!ok)
        {
            Debug("CreateProcessW failed err=" + Marshal.GetLastWin32Error() + " cmd=" + command);
            return null;
        }
        return pi;
    }

    static int WaitAndGetExitCode(PROCESS_INFORMATION pi)
    {
        WaitForSingleObject(pi.hProcess, 0xFFFFFFFF);
        uint code = 1;
        GetExitCodeProcess(pi.hProcess, out code);
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return unchecked((int)code);
    }

    // Start a child with the given std handles, using NUL for missing slots and
    // making the handles inheritable. Used when no shared console can pass
    // stdout/stderr to the child on its own.
    static PROCESS_INFORMATION? SpawnWithSavedStdio(string target, string[] args, uint flags, IntPtr inH, IntPtr outH, IntPtr errH)
    {
        IntPtr nulIn = IntPtr.Zero, nulOut = IntPtr.Zero;
        if (!IsValidHandle(inH)) { inH = OpenNul(false); nulIn = inH; }
        if (!IsValidHandle(outH)) { outH = OpenNul(true); nulOut = outH; }
        if (!IsValidHandle(errH)) { errH = nulOut != IntPtr.Zero ? nulOut : OpenNul(true); if (nulOut == IntPtr.Zero) nulOut = errH; }
        SetHandleInformation(inH, HANDLE_FLAG_INHERIT, HANDLE_FLAG_INHERIT);
        SetHandleInformation(outH, HANDLE_FLAG_INHERIT, HANDLE_FLAG_INHERIT);
        SetHandleInformation(errH, HANDLE_FLAG_INHERIT, HANDLE_FLAG_INHERIT);
        PROCESS_INFORMATION? pi = SpawnProcess(target, args, true, inH, outH, errH, flags, true);
        CloseIfValid(nulIn);
        CloseIfValid(nulOut);
        return pi;
    }

    static int SpawnWithForwardedStdio(string target, string[] args, uint flags)
    {
        IntPtr inH = GetStdHandle(STD_INPUT_HANDLE);
        IntPtr outH = GetStdHandle(STD_OUTPUT_HANDLE);
        IntPtr errH = GetStdHandle(STD_ERROR_HANDLE);
        PROCESS_INFORMATION? pi = HasConsole()
            ? SpawnProcess(target, args, false, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, flags, false)
            : SpawnWithSavedStdio(target, args, flags, inH, outH, errH);
        if (pi == null) return 1;
        return WaitAndGetExitCode(pi.Value);
    }

    // Start a detached copy of this shim as the service wrapper ("serve --service").
    static bool LaunchHiddenService()
    {
        string self = ExePath();
        IntPtr nulIn = OpenNul(false);
        IntPtr nulOut = OpenNul(true);
        PROCESS_INFORMATION? pi = SpawnProcess(
            self,
            new string[] { "serve", "--service" },
            true,
            nulIn,
            nulOut,
            nulOut,
            DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP,
            true);
        CloseIfValid(nulIn);
        CloseIfValid(nulOut);
        if (pi == null) return false;
        CloseHandle(pi.Value.hThread);
        CloseHandle(pi.Value.hProcess);
        return true;
    }

    static string StateFile()
    {
        string stateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (!string.IsNullOrEmpty(stateHome))
            return Path.Combine(stateHome, "opencode", "service.json");
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(profile, ".local", "state", "opencode", "service.json");
    }

    static string ReadServiceUrl()
    {
        try
        {
            string text = File.ReadAllText(StateFile());
            Match m = Regex.Match(text, "\"url\"\\s*:\\s*\"([^\"]+)\"");
            return m.Success ? m.Groups[1].Value : null;
        }
        catch { return null; }
    }

    static bool IsHealthy()
    {
        string url = ReadServiceUrl();
        if (url == null) return false;
        try
        {
            Uri uri = new Uri(url);
            using (var client = new System.Net.Sockets.TcpClient())
            {
                IAsyncResult result = client.BeginConnect(uri.Host, uri.Port, null, null);
                if (!result.AsyncWaitHandle.WaitOne(400)) return false;
                client.EndConnect(result);
                return true;
            }
        }
        catch { return false; }
    }

    static string WaitForHealthy(int timeoutMs)
    {
        int waited = 0;
        while (waited < timeoutMs)
        {
            string url = ReadServiceUrl();
            if (url != null && IsHealthy())
            {
                Debug("healthy url=" + url);
                return url;
            }
            Thread.Sleep(150);
            waited += 150;
        }
        Debug("wait for healthy timed out");
        return null;
    }

    static int StartHiddenServiceAndWait()
    {
        string url = ReadServiceUrl();
        if (url != null && IsHealthy())
        {
            Console.WriteLine(url);
            return 0;
        }
        if (!LaunchHiddenService()) { Debug("launch hidden service failed"); return 1; }
        Debug("waiting for health");
        string ready = WaitForHealthy(20000);
        if (ready == null)
        {
            Console.Error.WriteLine("OpenCode background service did not become ready.");
            return 1;
        }
        Console.Out.Flush();
        Console.WriteLine(ready);
        return 0;
    }

    static int RunServiceCommand(string target, string action)
    {
        if (action == "restart")
        {
            Debug("stopping service via real CLI");
            SpawnWithForwardedStdio(target, new string[] { "service", "stop" }, 0);
            // Give the old service a moment to release its registration and port.
            int waited = 0;
            while (waited < 5000 && IsHealthy()) { Thread.Sleep(150); waited += 150; }
        }
        return StartHiddenServiceAndWait();
    }

    static int Main(string[] args)
    {
        string target = ResolveTarget();
        if (target == null)
        {
            Console.Error.WriteLine("opencode-no-flash: real opencode binary target is missing.");
            return 1;
        }
        Debug("start exe=" + ExePath() + " target=" + target + " args=" + string.Join(" ", args));

        bool serve = args.Length > 0 && args[0] == "serve";
        bool serviceArg = false;
        foreach (string arg in args) if (arg == "--service") serviceArg = true;

        if (serve && serviceArg)
        {
            // Service wrapper: own a windowless console, forward stdio, stay alive.
            IntPtr savedIn = GetStdHandle(STD_INPUT_HANDLE);
            IntPtr savedOut = GetStdHandle(STD_OUTPUT_HANDLE);
            IntPtr savedErr = GetStdHandle(STD_ERROR_HANDLE);
            if (!AttachHiddenConsole())
            {
                Debug("failed to attach hidden console");
                return 2;
            }
            PROCESS_INFORMATION? pi = SpawnWithSavedStdio(target, args, 0, savedIn, savedOut, savedErr);
            if (pi == null) return 1;
            int code = WaitAndGetExitCode(pi.Value);
            Debug("real service exited code=" + code);
            return code;
        }

        if (args.Length >= 2 && args[0] == "service" && (args[1] == "start" || args[1] == "restart"))
        {
            return RunServiceCommand(target, args[1]);
        }

        // Interactive CLI: pre-start the hidden service so the CLI reuses it
        // and never spawns the real binary as a console-less service itself.
        bool interactive = args.Length == 0 || args[0] == "tui" || args[0] == "run";
        if (interactive && !IsHealthy())
        {
            if (LaunchHiddenService()) WaitForHealthy(15000);
        }

        return SpawnWithForwardedStdio(target, args, 0);
    }
}
