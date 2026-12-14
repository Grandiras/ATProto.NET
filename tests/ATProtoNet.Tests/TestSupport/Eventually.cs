namespace ATProtoNet.Tests.TestSupport;

/// <summary>Waits for what the code under test does off the path the test can await.</summary>
internal static class Eventually
{
    /// <summary>Waits (a few seconds at most) until a condition holds.</summary>
    public static Task HoldsAsync(Func<bool> condition, string because) =>
        HoldsAsync(() => Task.FromResult(condition()), because);

    /// <inheritdoc cref="HoldsAsync(Func{bool}, string)"/>
    public static async Task HoldsAsync(Func<Task<bool>> condition, string because)
    {
        for (var i = 0; i < 500; i++)
        {
            if (await condition())
                return;
            await Task.Delay(10);
        }

        Assert.Fail($"Never happened: {because}");
    }
}
