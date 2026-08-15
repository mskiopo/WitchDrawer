namespace WitchDrawer.Core.Services;

/// <summary>
/// Decides which canonical shell verbs the native context menu is allowed to expose.
///
/// The desktop-style context menu is built by the OS for the item's effective path. A
/// handful of verbs mutate file system state directly (delete, rename, cut) and would
/// bypass WitchDrawer's own <see cref="DrawerService"/>, leaving the SQLite database and
/// the restore-on-delete bookkeeping stale. Those verbs are filtered out so removal,
/// renaming, and restore continue to flow through the safe Core services.
/// </summary>
public static class ShellContextMenuPolicy
{
    private static readonly HashSet<string> BlockedVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "delete",
        "rename",
        "cut",
        "pintohome",
    };

    /// <summary>
    /// Returns <see langword="true"/> when the verb should be hidden from the native
    /// context menu. Unknown verbs (custom shell extensions like 7-Zip, antivirus, or
    /// Git) are kept so the menu stays faithful to the desktop experience.
    /// </summary>
    public static bool IsVerbBlocked(string? verb)
    {
        return !string.IsNullOrWhiteSpace(verb) && BlockedVerbs.Contains(verb);
    }

    /// <summary>
    /// Returns the set of blocked verbs. Exposed so the native menu builder can use the
    /// same policy without depending on the concrete <see cref="IContextMenu"/> wrapper.
    /// </summary>
    public static IReadOnlySet<string> BlockedVerbSet => BlockedVerbs;
}
