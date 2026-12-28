using System.Collections.Concurrent;
using System.Reflection;
using Darp.Ble.HciHost.Tests;
using Xunit.Sdk;
using Xunit.v3;

[assembly: LogHooksHaveToFire]

namespace Darp.Ble.HciHost.Tests;

/// <summary> Fails each test whose <see cref="HookedLoggerFactory"/> has a hook that did not fire, beside what else failed in it </summary>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class LogHooksHaveToFireAttribute : BeforeAfterTestAttribute
{
    private static readonly ConcurrentDictionary<string, ConcurrentBag<HookedLoggerFactory>> FactoriesByTest = new(
        StringComparer.Ordinal
    );

    /// <summary> Checks the factory's hooks once the current test ended </summary>
    public static void Watch(HookedLoggerFactory factory)
    {
        ITest test = TestContext.Current.Test ?? throw new InvalidOperationException("Hooks are for a running test");
        FactoriesByTest.GetOrAdd(test.UniqueID, _ => []).Add(factory);
    }

    public override void After(MethodInfo methodUnderTest, IXunitTest test)
    {
        if (!FactoriesByTest.TryRemove(test.UniqueID, out ConcurrentBag<HookedLoggerFactory>? factories))
            return;
        foreach (HookedLoggerFactory factory in factories)
            factory.ShouldHaveFired();
    }
}
