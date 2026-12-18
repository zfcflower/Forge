using Avalonia.Threading;
using Forge.App.Services;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The picture cache's adaptive budgets: trimming evicts the oldest entries above the active entry/byte budget while
/// keeping the newest one, clearing drops every cached picture, and resetting restores the normal budget. A cached picture
/// is recognised by the same instance coming back from <see cref="ChatPictures.AcquireAsync"/>; a reload after eviction
/// produces a new one.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ChatPictureBudgetTests
{
    private const string OnePixelPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    [Fact]
    public Task Trimming_shrinks_the_budget_clearing_drops_all_and_resetting_restores_the_normal_limit() => SharedUi.RunAsync(async () =>
    {
        var directory = TempDirectories.Create("forge-picture-budget-");
        try
        {
            ChatPictures.ResetBudget();
            ChatPictures.ClearCache();
            var firstPath = WritePng(directory, "a.png");
            var secondPath = WritePng(directory, "b.png");

            var first = await ChatPictures.AcquireAsync(firstPath, null);
            Assert.NotNull(first);
            first.Release();
            var second = await ChatPictures.AcquireAsync(secondPath, null);
            Assert.NotNull(second);
            second.Release();
            Settle();
            var cachedFirst = await ChatPictures.AcquireAsync(firstPath, null);
            Assert.Same(first, cachedFirst);
            cachedFirst!.Release();

            // A 1x1 bitmap costs four pixel bytes: a four-byte byte budget keeps only the newest entry, so the older
            // first picture is evicted even though the entry-count budget is not the limit.
            ChatPictures.TrimCache(24, 4);
            Settle();
            var reloadedFirst = await ChatPictures.AcquireAsync(firstPath, null);
            Assert.NotNull(reloadedFirst);
            Assert.NotSame(first, reloadedFirst);
            reloadedFirst.Release();

            // Clearing drops every entry, not just the ones over a budget.
            ChatPictures.ClearCache();
            Settle();
            var clearedFirst = await ChatPictures.AcquireAsync(firstPath, null);
            Assert.NotSame(reloadedFirst, clearedFirst);
            clearedFirst!.Release();

            // A one-entry entry budget evicts the first picture when the second is loaded.
            ChatPictures.ClearCache();
            ChatPictures.TrimCache(1, 48L * 1024 * 1024);
            Settle();
            var limitedFirst = await ChatPictures.AcquireAsync(firstPath, null);
            limitedFirst!.Release();
            var limitedSecond = await ChatPictures.AcquireAsync(secondPath, null);
            limitedSecond!.Release();
            Assert.NotSame(limitedFirst, limitedSecond);
            Settle();
            var evictedFirst = await ChatPictures.AcquireAsync(firstPath, null);
            Assert.NotSame(limitedFirst, evictedFirst);
            Assert.NotSame(limitedSecond, evictedFirst);
            evictedFirst!.Release();

            // Resetting restores the normal budget: loading a second picture no longer evicts the first one, and the
            // second picture evicted while the budget was one entry is loaded fresh.
            ChatPictures.ResetBudget();
            var retainedFirst = await ChatPictures.AcquireAsync(firstPath, null);
            Assert.Same(evictedFirst, retainedFirst);
            retainedFirst!.Release();
            var retainedSecond = await ChatPictures.AcquireAsync(secondPath, null);
            Assert.NotSame(limitedSecond, retainedSecond);
            retainedSecond!.Release();
            Settle();
            var stillFirst = await ChatPictures.AcquireAsync(firstPath, null);
            Assert.Same(evictedFirst, stillFirst);
            stillFirst!.Release();
        }
        finally
        {
            ChatPictures.ClearCache();
            ChatPictures.ResetBudget();
            TempDirectories.Delete(directory);
        }
    });

    private static string WritePng(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, Convert.FromBase64String(OnePixelPng));
        return path;
    }

    private static void Settle() => Dispatcher.UIThread.RunJobs();
}
