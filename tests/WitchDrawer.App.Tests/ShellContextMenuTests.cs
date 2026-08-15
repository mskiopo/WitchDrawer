using System.IO;
using WitchDrawer.Native.Shell;

namespace WitchDrawer.App.Tests;

public sealed class ShellContextMenuTests
{
    [Fact]
    public void CreateForPath_ExistingFile_DoesNotThrow()
    {
        // 真机冒烟验证：确认 IShellFolder.BindToObject + GetUIObjectOf(IContextMenu)
        // 的 COM 互操作签名在真实文件上能跑通，而不必弹出菜单。
        // 使用系统自带 notepad.exe，任何 Windows 上都存在。
        var target = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "notepad.exe");
        Assert.True(File.Exists(target));

        using var menu = ShellContextMenu.CreateForPath(target);
        Assert.NotNull(menu);
    }

    [Fact]
    public void ShowForPath_MissingPath_ThrowsFileNotFoundException()
    {
        var missingPath = Path.Combine(
            Path.GetTempPath(),
            "WitchDrawer.ShellContextMenu.Tests",
            Guid.NewGuid().ToString("N"),
            "missing.txt");

        // 路径校验在进入 Shell 之前完成，因此无需窗口句柄即可断言友好报错。
        var exception = Assert.Throws<FileNotFoundException>(
            () => ShellContextMenu.ShowForPath(nint.Zero, missingPath, 0, 0));

        Assert.Contains("missing", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ShowForPath_RelativePath_ResolvesToExistingOrThrowsHelpfully()
    {
        // 不存在的相对路径同样应在进入 Shell 前被拒绝，而不是把 Native 层拖进崩溃。
        var missingPath = Path.Combine("never", "exists", "file.txt");
        Assert.ThrowsAny<Exception>(
            () => ShellContextMenu.ShowForPath(nint.Zero, missingPath, 0, 0));
    }
}
