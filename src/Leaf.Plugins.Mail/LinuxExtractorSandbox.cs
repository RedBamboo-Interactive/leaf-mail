using System.Diagnostics;
using System.Globalization;

namespace Leaf.Plugins.Mail;

/// <summary>Builds the Linux attachment jail from host tools, the plugin helper and the shared runtime.</summary>
internal static class LinuxExtractorSandbox
{
    private const string Bubblewrap = "/usr/bin/bwrap";
    private const string Prlimit = "/usr/bin/prlimit";

    public static ProcessStartInfo? StartInfo(string helperPath, string? dotnetRoot)
    {
        dotnetRoot = ResolveDotnetRoot(dotnetRoot);
        if (dotnetRoot == null || !File.Exists(Bubblewrap) || !File.Exists(Prlimit))
            return null;

        var dotnet = Path.Combine(dotnetRoot, "dotnet");
        var host = Path.Combine(dotnetRoot, "host");
        var runtime = Path.Combine(dotnetRoot, "shared", "Microsoft.NETCore.App");
        var info = ExtractorSandbox.StartInfo(Prlimit);
        info.WorkingDirectory = "/";
        info.Environment["DOTNET_ROOT"] = "/dotnet";
        // RLIMIT_DATA also charges native allocations and runtime mappings. Leave room
        // for those so large documents reach the extractor's managed memory checks.
        info.Environment["DOTNET_GCHeapHardLimit"] = (ExtractorSandbox.JobMemoryLimit / 2).ToString("X", CultureInfo.InvariantCulture);
        var cpuSeconds = (int)ExtractorSandbox.CpuTimeLimit.TotalSeconds;
        foreach (var arg in new[]
        {
            FormattableString.Invariant($"--data={ExtractorSandbox.JobMemoryLimit}"),
            FormattableString.Invariant($"--cpu={cpuSeconds}:{cpuSeconds + 1}"),
            "--core=0", "--", Bubblewrap,
            "--unshare-user", "--disable-userns", "--unshare-pid", "--unshare-net",
            "--unshare-ipc", "--unshare-uts", "--die-with-parent", "--new-session",
            "--ro-bind-try", "/usr/lib", "/usr/lib",
            "--ro-bind-try", "/usr/lib64", "/usr/lib64",
            "--ro-bind-try", "/lib", "/lib",
            "--ro-bind-try", "/lib64", "/lib64",
            "--ro-bind", "/dev/null", "/dev/null",
            "--ro-bind", "/dev/urandom", "/dev/urandom",
            "--ro-bind", dotnet, "/dotnet/dotnet",
            "--ro-bind", host, "/dotnet/host",
            "--ro-bind", runtime, "/dotnet/shared/Microsoft.NETCore.App",
            "--ro-bind", Path.GetDirectoryName(helperPath)!, "/extractor",
            "--proc", "/proc", "--remount-ro", "/proc", "--remount-ro", "/",
            "--chdir", "/extractor", "--",
            "/dotnet/dotnet", "/extractor/" + Path.GetFileName(helperPath),
        }) info.ArgumentList.Add(arg);
        return info;
    }

    private static string? ResolveDotnetRoot(string? sharedRuntimeRoot)
    {
        // Released RedLeaf is self-contained. Its process may use a different runtime
        // from the framework-dependent extractor.
        var configured = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        foreach (var directory in new[] { sharedRuntimeRoot, configured, "/usr/lib/dotnet", "/usr/share/dotnet" })
        {
            if (directory == null || !Path.IsPathFullyQualified(directory)) continue;
            if (File.Exists(Path.Combine(directory, "dotnet"))
                && Directory.Exists(Path.Combine(directory, "host", "fxr"))
                && Directory.Exists(Path.Combine(directory, "shared", "Microsoft.NETCore.App")))
                return directory;
        }

        return null;
    }
}
