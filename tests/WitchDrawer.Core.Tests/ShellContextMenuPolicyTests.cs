using WitchDrawer.Core.Services;

namespace WitchDrawer.Core.Tests;

public sealed class ShellContextMenuPolicyTests
{
    [Theory]
    [InlineData("delete")]
    [InlineData("Delete")]
    [InlineData("DELETE")]
    [InlineData("rename")]
    [InlineData("cut")]
    [InlineData("pintohome")]
    public void IsVerbBlocked_StateMutatingVerbs_AreBlocked(string verb)
    {
        Assert.True(ShellContextMenuPolicy.IsVerbBlocked(verb));
    }

    [Theory]
    [InlineData("open")]
    [InlineData("openas")]
    [InlineData("runas")]
    [InlineData("runasuser")]
    [InlineData("properties")]
    [InlineData("print")]
    [InlineData("7-Zip")]
    [InlineData("opencontaining")]
    public void IsVerbBlocked_HarmlessVerbs_AreAllowed(string verb)
    {
        Assert.False(ShellContextMenuPolicy.IsVerbBlocked(verb));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("   ")]
    public void IsVerbBlocked_EmptyVerb_IsAllowed(string? verb)
    {
        Assert.False(ShellContextMenuPolicy.IsVerbBlocked(verb));
    }
}
