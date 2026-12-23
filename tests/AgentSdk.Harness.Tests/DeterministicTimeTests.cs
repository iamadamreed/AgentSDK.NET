using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed class DeterministicTimeTests
{
    [Test]
    public async Task FakeTimeProvider_Advances_Delay_Without_Wall_Clock_Wait()
    {
        DateTimeOffset start = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);
        FakeTimeProvider timeProvider = new(start);

        Task delayTask = Task.Delay(TimeSpan.FromMinutes(5), timeProvider);
        await Assert.That(delayTask.IsCompleted).IsFalse();

        timeProvider.Advance(TimeSpan.FromMinutes(4));
        await Assert.That(delayTask.IsCompleted).IsFalse();

        timeProvider.Advance(TimeSpan.FromMinutes(1));
        await delayTask.ConfigureAwait(false);

        await Assert.That(delayTask.IsCompletedSuccessfully).IsTrue();
        await Assert.That(timeProvider.GetUtcNow()).IsEqualTo(start.AddMinutes(5));
    }
}
