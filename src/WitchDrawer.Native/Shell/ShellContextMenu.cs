using System.ComponentModel;
using System.Runtime.InteropServices;
using WitchDrawer.Core.Services;

namespace WitchDrawer.Native.Shell;

/// <summary>
/// Wraps the Windows Shell <c>IContextMenu</c> interface so a WitchDrawer item can be
/// right-clicked and receive the same native context menu the Desktop and Explorer show
/// (Open, Open with, Run as administrator, Properties, third-party extensions, etc.).
///
/// Verbs that would bypass WitchDrawer's data bookkeeping (delete, rename, cut) are
/// filtered according to <see cref="ShellContextMenuPolicy"/>.
///
/// <para>
/// The menu is shown modally via <c>TrackPopupMenu</c>. Top-level command selections come
/// back as the function return value, while sub-menu selections (such as "Open with"
/// children) are delivered as <c>WM_COMMAND</c> to the owner window. The owner window must
/// therefore forward <c>WM_COMMAND</c>, <c>WM_INITMENUPOPUP</c>, <c>WM_DRAWITEM</c> and
/// <c>WM_MEASUREITEM</c> to <see cref="HandleMenuMessage"/> while the menu is open so that
/// third-party extensions and owner-drawn sub-items behave. A <see cref="ShellContextMenu"/>
/// instance stays alive for the duration of the modal menu.
/// </para>
///
/// <para>
/// Two invocation strategies are used: normal verbs go through
/// <c>IContextMenu.InvokeCommand</c>, while "runas" (Run as administrator) is re-invoked
/// through <c>ShellExecuteEx</c> with the <c>runas</c> verb, which triggers the UAC consent
/// dialog correctly.
/// </para>
///
/// <para>
/// All entry points must be called on the WPF UI thread with a valid owner window handle.
/// </para>
/// </summary>
public sealed class ShellContextMenu : IDisposable
{
    private static readonly Guid IidIShellFolder = new("000214E6-0000-0000-C000-000000000046");
    private static readonly Guid IidIContextMenu = new("000214E4-0000-0000-C000-000000000046");

    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmNonotify = 0x0080;
    private const uint TpmRightButton = 0x0002;

    private const uint CmfNormal = 0x00000000;
    private const uint CmfExplore = 0x00000004;
    private const uint CmfCanRename = 0x00000010;
    private const uint CmfIncludeStatic = 0x00000040;

    private const int MenuFirstId = 1;
    private const int MenuLastId = 0x7FFF;

    private const int MfByPosition = 0x0400;

    private const int ErrorCancelled = 0x000004C7;

    private const int SwShowNormal = 1;

    private const uint GcsVerbW = 0x00000004;

    private const int MaxVerbLength = 256;

    /// <summary>WM_INITMENUPOPUP — forwarded to the shell so sub-menus build correctly.</summary>
    public const int MenuMessageInitMenuPopup = 0x0117;

    /// <summary>WM_DRAWITEM — forwarded for owner-drawn extension menu items.</summary>
    public const int MenuMessageDrawItem = 0x002B;

    /// <summary>WM_MEASUREITEM — forwarded for owner-drawn extension menu items.</summary>
    public const int MenuMessageMeasureItem = 0x002C;

    /// <summary>WM_COMMAND — a sub-menu command selection.</summary>
    public const int MenuMessageCommand = 0x0111;

    private IContextMenu? _contextMenu;
    private nint _menuHandle;
    private string? _invocationPath;

    private ShellContextMenu(IContextMenu contextMenu)
    {
        _contextMenu = contextMenu;
    }

    /// <summary>
    /// Creates a context menu for <paramref name="filePath"/>. Call <see cref="Show"/> to
    /// display it, forward owner-window menu messages to <see cref="HandleMenuMessage"/>
    /// while it is open, and <see cref="Dispose"/> it when finished.
    /// </summary>
    public static ShellContextMenu CreateForPath(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            throw new FileNotFoundException("Cannot show a context menu for a missing path.", fullPath);
        }

        var parentDirectory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parentDirectory))
        {
            throw new InvalidOperationException($"Cannot resolve a shell folder for path '{fullPath}'.");
        }

        var parentPidl = NativeMethods.ILCreateFromPathW(parentDirectory);
        if (parentPidl == nint.Zero)
        {
            throw new InvalidOperationException($"Cannot resolve shell folder for directory '{parentDirectory}'.");
        }

        try
        {
            var childPidl = NativeMethods.ILCreateFromPathW(fullPath);
            if (childPidl == nint.Zero)
            {
                throw new InvalidOperationException($"Cannot resolve shell item for '{fullPath}'.");
            }

            try
            {
                NativeMethods.SHGetDesktopFolder(out var desktopFolder);
                try
                {
                    var shellFolderIid = IidIShellFolder;
                    var bindResult = desktopFolder.BindToObject(
                        parentPidl,
                        nint.Zero,
                        ref shellFolderIid,
                        out var parentFolder);
                    if (bindResult < 0 || parentFolder is null)
                    {
                        throw new InvalidOperationException($"BindToObject failed with HRESULT 0x{bindResult:X8}.");
                    }

                    try
                    {
                        return Create(parentFolder, childPidl, fullPath);
                    }
                    finally
                    {
                        Marshal.FinalReleaseComObject(parentFolder);
                    }
                }
                finally
                {
                    Marshal.FinalReleaseComObject(desktopFolder);
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(childPidl);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(parentPidl);
        }
    }

    /// <summary>
    /// Convenience wrapper that creates, shows, and disposes the menu in one call. It cannot
    /// forward sub-menu messages, so it only handles top-level command selections. Prefer
    /// <see cref="CreateForPath"/> plus <see cref="HandleMenuMessage"/> for full fidelity.
    /// </summary>
    public static string? ShowForPath(nint ownerWindowHandle, string filePath, int screenX, int screenY)
    {
        using var menu = CreateForPath(filePath);
        return menu.Show(ownerWindowHandle, screenX, screenY);
    }

    private static ShellContextMenu Create(IShellFolder parentFolder, nint childPidl, string fullPath)
    {
        // childPidl 来自 ILCreateFromPathW 是「绝对 PIDL」，而 GetUIObjectOf 期望的是
        // 相对于 parentFolder 的单层「子 PIDL」。用 ILFindLastID 提取最后一层。
        var relativeChild = NativeMethods.ILFindLastID(childPidl);
        var contextMenuIid = IidIContextMenu;
        IntPtr[] childPidlList = [relativeChild];
        var uiResult = parentFolder.GetUIObjectOf(
            0,
            1,
            childPidlList,
            ref contextMenuIid,
            IntPtr.Zero,
            out var unknown);

        if (uiResult < 0 || unknown == IntPtr.Zero)
        {
            throw new InvalidOperationException($"GetUIObjectOf(IContextMenu) failed with HRESULT 0x{uiResult:X8}.");
        }

        var contextMenu = (IContextMenu)Marshal.GetObjectForIUnknown(unknown);
        return new ShellContextMenu(contextMenu) { _invocationPath = fullPath };
    }

    /// <summary>
    /// Displays the menu modally and invokes the selected top-level command. Returns the
    /// canonical verb of the invoked command, or <see langword="null"/> when dismissed.
    /// The owner window must forward WM_COMMAND / WM_INITMENUPOPUP / WM_DRAWITEM /
    /// WM_MEASUREITEM to <see cref="HandleMenuMessage"/> for sub-menu actions to work.
    /// </summary>
    public string? Show(nint ownerWindowHandle, int screenX, int screenY)
    {
        _menuHandle = NativeMethods.CreatePopupMenu();
        if (_menuHandle == nint.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePopupMenu failed.");
        }

        try
        {
            var hr = _contextMenu!.QueryContextMenu(
                _menuHandle,
                0,
                MenuFirstId,
                MenuLastId,
                CmfNormal | CmfExplore | CmfIncludeStatic | CmfCanRename);
            if (hr < 0)
            {
                throw new Win32Exception(hr, "IContextMenu.QueryContextMenu failed.");
            }

            RemoveBlockedVerbs();

            if (NativeMethods.GetMenuItemCount(_menuHandle) == 0)
            {
                return null;
            }

            var selectedCommandId = NativeMethods.TrackPopupMenuEx(
                _menuHandle,
                TpmReturnCmd | TpmNonotify | TpmRightButton,
                screenX,
                screenY,
                ownerWindowHandle,
                nint.Zero);

            if (selectedCommandId is <= 0 or > MenuLastId)
            {
                return null;
            }

            var verb = GetVerb(selectedCommandId);
            Invoke(selectedCommandId, verb, _invocationPath ?? string.Empty);
            return verb;
        }
        finally
        {
            NativeMethods.DestroyMenu(_menuHandle);
            _menuHandle = nint.Zero;
        }
    }

    /// <summary>
    /// Forwards a menu-related window message to the shell context menu so sub-menu actions
    /// and owner-drawn extension icons work. Returns <see langword="true"/> when the message
    /// was consumed. The owner window's message hook must call this while the menu is open.
    /// </summary>
    public bool HandleMenuMessage(uint message, nint wParam, nint lParam, ref nint result)
    {
        if (_contextMenu is null || _menuHandle == nint.Zero)
        {
            return false;
        }

        if (message == MenuMessageCommand)
        {
            var commandId = unchecked((int)(wParam.ToInt64() & 0xFFFF));
            if (commandId is >= MenuFirstId and <= MenuLastId)
            {
                var verb = GetVerb(commandId);
                Invoke(commandId, verb, _invocationPath ?? string.Empty);
                return true;
            }
        }

        if (_contextMenu is IContextMenu3 contextMenu3)
        {
            if (contextMenu3.HandleMenuMsg2(message, wParam, lParam, ref result) >= 0)
            {
                return true;
            }
        }

        if (_contextMenu is IContextMenu2 contextMenu2)
        {
            return contextMenu2.HandleMenuMsg(message, wParam, lParam) >= 0;
        }

        return false;
    }

    private void Invoke(int commandId, string? verb, string fullPath)
    {
        // 提权类 verb 统一走 ShellExecuteEx(runas) 触发 UAC 提权，绝不走 InvokeCommand 的
        // 偏移调用——后者在 Win11 上会把「以管理员身份运行」退化成「以其他用户身份运行」，
        // 弹出一个要求输入账号密码的凭据窗口。runas 与 runasuser 都按提权语义处理。
        if (string.Equals(verb, "runas", StringComparison.OrdinalIgnoreCase)
            || string.Equals(verb, "runasuser", StringComparison.OrdinalIgnoreCase))
        {
            InvokeElevated(fullPath);
            return;
        }

        var info = new CmInvokeCommandInfoEx
        {
            cbSize = Marshal.SizeOf<CmInvokeCommandInfoEx>(),
            fMask = 0,
            hwnd = IntPtr.Zero,
            lpVerb = new nint(commandId),
            lpParameters = null,
            lpDirectory = null,
            nShow = SwShowNormal,
        };

        var hresult = _contextMenu!.InvokeCommand(ref info);
        if (hresult < 0)
        {
            throw new Win32Exception(hresult, "IContextMenu.InvokeCommand failed.");
        }
    }

    private void InvokeElevated(string fullPath)
    {
        var info = new ShellExecuteInfo
        {
            cbSize = Marshal.SizeOf<ShellExecuteInfo>(),
            fMask = 0,
            hwnd = IntPtr.Zero,
            lpVerb = "runas",
            lpFile = fullPath,
            lpParameters = null,
            lpDirectory = Path.GetDirectoryName(fullPath),
            nShow = SwShowNormal,
        };

        if (!NativeMethods.ShellExecuteExW(ref info))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != ErrorCancelled)
            {
                throw new Win32Exception(error, "ShellExecuteEx(runas) failed.");
            }
        }

        if (info.hProcess != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(info.hProcess);
        }
    }

    private void RemoveBlockedVerbs()
    {
        // 只过滤顶层菜单：delete / rename / cut 等危险项由 Shell 放在顶层，子菜单里是
        // "打开方式"等无害项。子菜单项的命令 ID 映射与顶层不一致，递归过滤风险高且收益低。
        var count = NativeMethods.GetMenuItemCount(_menuHandle);
        for (var index = count - 1; index >= 0; index--)
        {
            var commandId = NativeMethods.GetMenuItemID(_menuHandle, index);
            if (commandId == -1)
            {
                // 分隔符或子菜单（无独立命令 ID），跳过。
                continue;
            }

            var verb = GetVerb(commandId);
            if (ShellContextMenuPolicy.IsVerbBlocked(verb))
            {
                NativeMethods.RemoveMenu(_menuHandle, index, MfByPosition);
            }
        }
    }

    private string? GetVerb(int commandId)
    {
        var buffer = new char[MaxVerbLength];
        var hresult = _contextMenu!.GetCommandString(
            new nint(commandId),
            GcsVerbW,
            nint.Zero,
            buffer,
            MaxVerbLength);

        if (hresult < 0)
        {
            return null;
        }

        return new string(buffer).TrimEnd('\0');
    }

    public void Dispose()
    {
        if (_menuHandle != nint.Zero)
        {
            NativeMethods.DestroyMenu(_menuHandle);
            _menuHandle = nint.Zero;
        }

        if (_contextMenu is not null)
        {
            Marshal.FinalReleaseComObject(_contextMenu);
            _contextMenu = null;
        }

        GC.SuppressFinalize(this);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CmInvokeCommandInfoEx
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public nint lpVerb;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public uint dwHotKey;
        public IntPtr hIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public string? lpVerb;
        public string? lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    [ComImport]
    [Guid("000214E6-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        [PreserveSig]
        int ParseDisplayName(nint hwnd, nint pbc, [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName, out uint pchEaten, out nint ppidl, ref uint pdwAttributes);

        [PreserveSig]
        int EnumObjects(nint hwnd, uint grfFlags, out nint ppenumIdList);

        [PreserveSig]
        int BindToObject(nint pidl, nint pbc, [In] ref Guid riid, out IShellFolder ppv);

        [PreserveSig]
        int BindToStorage(nint pidl, nint pbc, [In] ref Guid riid, out nint ppv);

        [PreserveSig]
        int CompareIDs(nint lParam, nint pidl1, nint pidl2);

        [PreserveSig]
        int CreateViewObject(nint hwndOwner, [In] ref Guid riid, out nint ppv);

        [PreserveSig]
        int GetAttributesOf(uint cidl, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] apidl, ref uint rgfInOut);

        [PreserveSig]
        int GetUIObjectOf(uint hwndOwner, uint cidl, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[] apidl, ref Guid riid, IntPtr rgfReserved, out IntPtr ppv);

        [PreserveSig]
        int GetDisplayNameOf(nint pidl, uint uFlags, out nint pName);

        [PreserveSig]
        int SetNameOf(nint hwnd, nint pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszName, uint uFlags, out nint ppidlOut);
    }

    [ComImport]
    [Guid("000214E4-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig]
        int QueryContextMenu(nint hMenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);

        [PreserveSig]
        int InvokeCommand(ref CmInvokeCommandInfoEx pici);

        [PreserveSig]
        int GetCommandString(nint idCmd, uint uType, nint pwReserved, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 4)] char[] pszName, int cchMax);
    }

    [ComImport]
    [Guid("000214F4-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu2 : IContextMenu
    {
        [PreserveSig]
        new int QueryContextMenu(nint hMenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);

        [PreserveSig]
        new int InvokeCommand(ref CmInvokeCommandInfoEx pici);

        [PreserveSig]
        new int GetCommandString(nint idCmd, uint uType, nint pwReserved, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 4)] char[] pszName, int cchMax);

        [PreserveSig]
        int HandleMenuMsg(uint uMsg, nint wParam, nint lParam);
    }

    [ComImport]
    [Guid("000214F4-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu3 : IContextMenu2
    {
        [PreserveSig]
        new int QueryContextMenu(nint hMenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);

        [PreserveSig]
        new int InvokeCommand(ref CmInvokeCommandInfoEx pici);

        [PreserveSig]
        new int GetCommandString(nint idCmd, uint uType, nint pwReserved, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 4)] char[] pszName, int cchMax);

        [PreserveSig]
        new int HandleMenuMsg(uint uMsg, nint wParam, nint lParam);

        [PreserveSig]
        int HandleMenuMsg2(uint uMsg, nint wParam, nint lParam, ref nint plResult);
    }

    private static class NativeMethods
    {
        [DllImport("shell32.dll", ExactSpelling = true)]
        public static extern void SHGetDesktopFolder(out IShellFolder ppshf);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern nint ILCreateFromPathW([MarshalAs(UnmanagedType.LPWStr)] string pszPath);

        [DllImport("shell32.dll", ExactSpelling = true)]
        public static extern nint ILFindLastID(nint pidl);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern nint CreatePopupMenu();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool DestroyMenu(nint hMenu);

        [DllImport("user32.dll")]
        public static extern int GetMenuItemCount(nint hMenu);

        [DllImport("user32.dll")]
        public static extern int GetMenuItemID(nint hMenu, int nPos);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RemoveMenu(nint hMenu, int uPosition, int uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int TrackPopupMenuEx(nint hMenu, uint uFlags, int x, int y, nint hwnd, nint lptpm);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ShellExecuteExW(ref ShellExecuteInfo pExecInfo);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr hObject);
    }
}
