using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace ChatGPTQuota
{
    sealed class CodexSource
    {
        public readonly string Path, Label;
        public CodexSource(string path, string label) { Path = path; Label = label; }
    }

    static class CodexInstallations
    {
        public static List<CodexSource> Find(string preferred, CodexSource previous)
        {
            if (!String.IsNullOrWhiteSpace(preferred))
                return File.Exists(preferred) ? new List<CodexSource> { new CodexSource(preferred, "手动选择的 Codex") } :
                    new List<CodexSource>();
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var sources = new List<CodexSource>();
            if (previous != null) sources.Add(previous);
            Add(sources, AppDomain.CurrentDomain.BaseDirectory, "便携目录");
            Add(sources, Environment.GetEnvironmentVariable("CODEX_INSTALL_DIR"), "独立 CLI 自定义目录");
            Add(sources, Environment.GetEnvironmentVariable("CODEX_INSTALL_DIR", EnvironmentVariableTarget.User), "独立 CLI 自定义目录");
            Add(sources, Path.Combine(local, @"Programs\OpenAI\Codex\bin"), "官方独立 CLI");
            Add(sources, Path.Combine(local, @"Microsoft\WinGet\Links"), "WinGet");
            var desktop = Path.Combine(local, @"OpenAI\Codex\bin");
            foreach (var directory in RecentDirectories(desktop))
                Add(sources, directory, "ChatGPT 桌面版运行时");
            Add(sources, desktop, "ChatGPT 桌面版运行时");

            var directories = new List<string> { Path.Combine(roaming, "npm"), Environment.GetEnvironmentVariable("NPM_CONFIG_PREFIX") };
            foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
                directories.AddRange((Environment.GetEnvironmentVariable("PATH", target) ?? "").Split(Path.PathSeparator));
            foreach (var entry in directories.Where(d => !String.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string directory = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
                if (directory.Length < 3 || directory[1] != ':' || (directory[2] != '\\' && directory[2] != '/')) continue;
                try
                {
                    Add(sources, directory, "PATH 中的 Codex");
                    AddNpm(sources, Path.Combine(directory, @"node_modules\@openai"));
                }
                catch (ArgumentException) { }
            }
            foreach (string root in DesktopPackages())
                Add(sources, Path.Combine(root, @"app\resources"), "Microsoft Store 桌面版运行时");
            return sources.Where(s => File.Exists(s.Path)).GroupBy(s => s.Path, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First()).ToList();
        }

        static void Add(List<CodexSource> sources, string directory, string label)
        {
            if (String.IsNullOrWhiteSpace(directory)) return;
            try { sources.Add(new CodexSource(Path.GetFullPath(Path.Combine(directory, "codex.exe")), label)); }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (PathTooLongException) { }
        }

        static void AddNpm(List<CodexSource> sources, string scope)
        {
            bool arm = (Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") ??
                Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE")) == "ARM64";
            var install = Path.Combine(scope, "codex");
            foreach (string arch in arm ? new[] { "arm64", "x64" } : new[] { "x64" })
            {
                string target = (arch == "arm64" ? "aarch64" : "x86_64") + "-pc-windows-msvc";
                string native = "codex-win32-" + arch;
                foreach (var vendor in new[] { Path.Combine(scope, native, "vendor"),
                    Path.Combine(install, @"node_modules\@openai", native, "vendor"), Path.Combine(install, "vendor") })
                    foreach (var dir in new[] { "codex", "bin" })
                        Add(sources, Path.Combine(vendor, target, dir), "npm 安装的 Codex");
            }
        }

        static string[] RecentDirectories(string root)
        {
            try { return Directory.GetDirectories(root).OrderByDescending(Directory.GetLastWriteTimeUtc).ToArray(); }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
        }

        const int InsufficientBuffer = 122;
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int GetPackagesByPackageFamily(string family, ref uint count, [Out] IntPtr[] names,
            ref uint length, IntPtr buffer);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int GetPackagePathByFullName(string name, ref uint length, StringBuilder path);

        static IEnumerable<string> DesktopPackages()
        {
            foreach (var family in new[] { "OpenAI.Codex_2p2nqsd0c76g0", "OpenAI.ChatGPT-Desktop_2p2nqsd0c76g0" })
            {
                uint count = 0, length = 0;
                if (GetPackagesByPackageFamily(family, ref count, null, ref length, IntPtr.Zero) != InsufficientBuffer || count == 0)
                    continue;
                var names = new IntPtr[count];
                var buffer = Marshal.AllocHGlobal(checked((int)length * sizeof(char)));
                try
                {
                    if (GetPackagesByPackageFamily(family, ref count, names, ref length, buffer) != 0) continue;
                    foreach (var pointer in names.Take((int)count))
                    {
                        string name = Marshal.PtrToStringUni(pointer);
                        uint pathLength = 0;
                        if (GetPackagePathByFullName(name, ref pathLength, null) != InsufficientBuffer) continue;
                        var path = new StringBuilder((int)pathLength);
                        if (GetPackagePathByFullName(name, ref pathLength, path) == 0) yield return path.ToString();
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }
    }
}
