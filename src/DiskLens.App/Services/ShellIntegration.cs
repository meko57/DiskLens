using Microsoft.Win32;

namespace DiskLens.App.Services;

/// <summary>
/// Per-user Explorer verb "DiskLens ile tara" under <c>HKCU\Software\Classes\{Directory, Directory\Background, Drive}\shell\DiskLens</c>
/// (no admin needed). On Windows 11 it appears under "Show more options".
/// </summary>
internal sealed class ShellIntegration
{
    public const string VerbName = "DiskLens";
    public const string DefaultClassesPath = @"Software\Classes";
    public static readonly string[] Targets = ["Directory", @"Directory\Background", "Drive"];

    private readonly RegistryKey _root;
    private readonly string _classesPath;

    /// <param name="root">Normally <see cref="Registry.CurrentUser"/>.</param>
    /// <param name="classesPath">Normally <c>Software\Classes</c>; tests pass a scratch key.</param>
    public ShellIntegration(RegistryKey root, string classesPath = DefaultClassesPath)
    {
        _root = root;
        _classesPath = classesPath;
    }

    public static ShellIntegration ForCurrentUser() => new(Registry.CurrentUser);

    /// <summary><c>"&lt;exe&gt;" "%V"</c> — %V is the folder (or the background's folder, or the drive root).</summary>
    public static string BuildCommand(string exePath) => "\"" + exePath + "\" \"%V\"";

    public static string BuildIcon(string exePath) => "\"" + exePath + "\",0";

    public string VerbKeyPath(string target) => _classesPath + "\\" + target + "\\shell\\" + VerbName;

    public void Register(string exePath, string menuText)
    {
        foreach (string t in Targets)
        {
            using var verb = _root.CreateSubKey(VerbKeyPath(t), writable: true);
            verb.SetValue("", menuText, RegistryValueKind.String);
            verb.SetValue("Icon", BuildIcon(exePath), RegistryValueKind.String);
            using var cmd = verb.CreateSubKey("command", writable: true);
            cmd.SetValue("", BuildCommand(exePath), RegistryValueKind.String);
        }
    }

    public void Unregister()
    {
        foreach (string t in Targets) _root.DeleteSubKeyTree(VerbKeyPath(t), throwOnMissingSubKey: false);
    }

    /// <summary>True when every target has a command; <paramref name="registeredCommand"/> is the first one found.</summary>
    public bool IsRegistered(out string? registeredCommand, out string? registeredText)
    {
        registeredCommand = null;
        registeredText = null;
        bool all = true;
        foreach (string t in Targets)
        {
            using var verb = _root.OpenSubKey(VerbKeyPath(t));
            using var cmd = verb?.OpenSubKey("command");
            string? c = cmd?.GetValue("") as string;
            if (c == null) { all = false; continue; }
            registeredCommand ??= c;
            registeredText ??= verb?.GetValue("") as string;
        }
        return all && registeredCommand != null;
    }

    /// <summary>
    /// Applies the option: registers (or re-registers when the exe path or the localized text changed) or removes the verb.
    /// Returns true when the registry was written.
    /// </summary>
    public bool Sync(bool enabled, string exePath, string menuText)
    {
        if (!enabled)
        {
            if (!IsRegistered(out _, out _) && !AnyPresent()) return false;
            Unregister();
            return true;
        }
        if (IsRegistered(out string? cmd, out string? text) &&
            string.Equals(cmd, BuildCommand(exePath), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(text, menuText, StringComparison.Ordinal))
            return false;
        Register(exePath, menuText);
        return true;
    }

    private bool AnyPresent()
    {
        foreach (string t in Targets)
        {
            using var k = _root.OpenSubKey(VerbKeyPath(t));
            if (k != null) return true;
        }
        return false;
    }
}
