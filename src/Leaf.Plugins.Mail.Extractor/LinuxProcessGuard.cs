using System.Runtime.InteropServices;

/// <summary>Closes process creation inside the Linux attachment jail before reading the request.</summary>
internal static class LinuxProcessGuard
{
    private const uint Allow = 0x7fff0000;
    private const uint Errno = 0x00050000;
    private const uint PermissionDenied = Errno | 1;
    private const uint NotImplemented = Errno | 38;
    private const uint CloneThread = 0x00010000;
    private const int MaskedEqual = 7;

    public static bool TryInstall()
    {
        try
        {
            var filter = seccomp_init(Allow);
            if (filter == IntPtr.Zero) return false;
            try
            {
                return Deny(filter, "execve", PermissionDenied)
                    && Deny(filter, "execveat", PermissionDenied)
                    && Deny(filter, "fork", PermissionDenied)
                    && Deny(filter, "vfork", PermissionDenied)
                    // glibc retries clone for threads when clone3 is unavailable.
                    && Deny(filter, "clone3", NotImplemented)
                    && DenyProcessClone(filter)
                    && seccomp_load(filter) == 0;
            }
            finally { seccomp_release(filter); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    private static bool Deny(IntPtr filter, string name, uint action)
    {
        var syscall = seccomp_syscall_resolve_name(name);
        return syscall >= 0 && seccomp_rule_add_array(filter, action, syscall, 0, null) == 0;
    }

    private static bool DenyProcessClone(IntPtr filter)
    {
        var clone = seccomp_syscall_resolve_name("clone");
        return clone >= 0 && seccomp_rule_add_array(filter, PermissionDenied, clone, 1,
            [new(0, MaskedEqual, CloneThread, 0)]) == 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ArgumentComparison(uint Index, int Operator, ulong Mask, ulong Value);

    private const string Library = "libseccomp.so.2";

    [DllImport(Library, ExactSpelling = true)] private static extern IntPtr seccomp_init(uint action);
    [DllImport(Library, ExactSpelling = true)] private static extern void seccomp_release(IntPtr filter);
    [DllImport(Library, ExactSpelling = true)] private static extern int seccomp_load(IntPtr filter);
    [DllImport(Library, ExactSpelling = true)] private static extern int seccomp_syscall_resolve_name([MarshalAs(UnmanagedType.LPStr)] string name);
    [DllImport(Library, ExactSpelling = true)] private static extern int seccomp_rule_add_array(
        IntPtr filter, uint action, int syscall, uint comparisonCount, [In] ArgumentComparison[]? comparisons);
}
