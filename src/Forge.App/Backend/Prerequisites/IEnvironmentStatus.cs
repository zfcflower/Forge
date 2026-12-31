namespace Forge.App.Backend.Prerequisites;

/// <summary>
/// The live environment report the setup prompt follows: the latest report plus the event raised after each one is published.
/// The production implementation is <see cref="PrerequisiteService"/>; a test can publish controlled reports without a probe.
/// </summary>
internal interface IEnvironmentStatus
{
    EnvironmentReport Current { get; }

    event Action<EnvironmentReport>? Changed;
}
