using Forge.ScriptRuntime;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a script executor says when it refuses an artifact. The two module version ids only ever differ because the extension
/// host that compiled the script and the executor that received it loaded different builds of the script runtime — a rebuild
/// or an update while Forge was running — so the words a user gets name that cause and what to do about it. Reporting the
/// two ids alone left the report this pins unexplained: the ids say what differs, never how to recover.
/// </summary>
public sealed class ScriptArtifactTests
{
    // forge-script-runtime/R4
    [Fact]
    public void A_descriptor_from_another_script_runtime_is_refused_with_the_cause_and_the_remedy()
    {
        var descriptor = new ScriptArtifactDescriptor(
            "ForgeScript0123456789abcdef",
            "source-hash",
            "cache-key",
            ScriptArtifact.ContractVersion,
            ScriptArtifact.RuntimeVersion,
            ScriptArtifact.DefaultEntryPointType,
            ScriptArtifact.DefaultEntryPointMethod,
            "11111111111111111111111111111111",
            new string('0', 64),
            1234);

        var exception = Assert.Throws<ScriptArtifactException>(() => ScriptArtifact.ValidateDescriptor(descriptor));

        Assert.Equal(
            "The script was compiled against script runtime 11111111-1111-1111-1111-111111111111; this executor runs "
            + $"{ScriptArtifact.GlobalsModuleVersionId:D}. The extension host that compiled the script and this executor "
            + "loaded different builds of it, which happens when Forge is rebuilt or updated while it is running: restart "
            + "Forge, then run the script again.",
            exception.Message);
    }
}
