using Forge.App.Backend;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The Windows toast logo comes from the AppUserModelId registry entry's IconUri, which the shell resolves and caches
/// per logon session. It therefore has to point at a copy in the user's data directory: a path next to the executable
/// dies as soon as that release folder is replaced, and the cached icon stays broken for the rest of the session.
/// </summary>
public sealed class ForgeNotificationIdentityTests : IDisposable
{
    private readonly string dir = TempDirectories.Create("forge-notify-icon-");

    public void Dispose() => TempDirectories.Delete(dir);

    [Fact]
    public void The_registered_icon_is_a_copy_inside_the_user_data_directory()
    {
        var registered = ForgeNotificationIdentity.EnsureUserIcon(dir);

        Assert.Equal(Path.Combine(dir, "Assets", "forge.png"), registered);
        Assert.NotEqual(ForgeNotificationIdentity.IconPath, registered);
        Assert.Equal(File.ReadAllBytes(ForgeNotificationIdentity.IconPath), File.ReadAllBytes(registered));
    }

    [Fact]
    public void A_stale_copy_is_replaced_with_the_shipped_icon()
    {
        var target = Path.Combine(dir, "Assets", "forge.png");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllBytes(target, [0x00, 0x01, 0x02]);

        var registered = ForgeNotificationIdentity.EnsureUserIcon(dir);

        Assert.Equal(target, registered);
        Assert.Equal(File.ReadAllBytes(ForgeNotificationIdentity.IconPath), File.ReadAllBytes(registered));
    }
}
