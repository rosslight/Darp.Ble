namespace Darp.Ble.Hci.Tests;

internal static class ShouldlyExtensions
{
    public static void ShouldAllSatisfy<T>(this IEnumerable<T> enums, Action<T> action)
    {
        foreach (T t in enums)
            action(t);
    }
}
