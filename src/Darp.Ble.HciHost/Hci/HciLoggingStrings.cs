using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Darp.BinaryObjects;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Hci;

/// <summary> String constants for the Darp.Ble.Hci specific logging </summary>
internal static class HciLoggingStrings
{
    /// <summary> The name of the Darp.Ble.Hci activity </summary>
    public const string ActivityName = "Darp.Ble.Hci";

    /// <summary> The name of the Darp.Ble.Hci activity </summary>
    public const string TracingActivityName = "Darp.Ble.Hci.Tracing";

    private static IEnumerable<(string, object?)> Deconstruct<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T
    >(string name, T obj)
    {
        PropertyInfo[] properties = typeof(T).GetProperties(BindingFlags.Instance | BindingFlags.Public);
        for (var index = 0; index < properties.Length; index++)
        {
            PropertyInfo propertyInfo = properties[index];
            object? value = propertyInfo.GetValue(obj);
            value = value switch
            {
                ReadOnlyMemory<byte> x => x.ToArray(),
                ReadOnlyMemory<ushort> x => x.ToArray(),
                _ => value,
            };
            yield return ($"{name}.O{index:00}_{propertyInfo.Name}", value);
        }

        if (obj is IBinaryWritable writable)
            yield return ($"{name}.RawBytes", writable.ToArrayLittleEndian());
    }

    /// <summary> Deconstruct a packet and add it to the activity as tags, if the settings allow it </summary>
    /// <param name="activity"> The activity to add the tags to </param>
    /// <param name="name"> The name of the object to deconstruct </param>
    /// <param name="obj"> The object </param>
    /// <param name="settings"> What spans may contain </param>
    /// <typeparam name="T"> The type of the object to add </typeparam>
    public static void SetDeconstructedTags<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T
    >(this Activity activity, string name, T obj, HciSettings settings)
    {
        ArgumentNullException.ThrowIfNull(activity);
        if (!settings.IncludeAddresses)
            return;

        foreach ((string key, object? value) in Deconstruct(name, obj))
            activity.SetTag(key, value);
    }

    /// <summary> Begin a scope with the packet fields, if the settings allow it </summary>
    /// <param name="logger"> The logger to add the scope to </param>
    /// <param name="obj"> The object </param>
    /// <param name="settings"> What logs may contain </param>
    /// <typeparam name="T"> The type of the object to add </typeparam>
    /// <returns> The disposable of the scope </returns>
    public static IDisposable? BeginDeconstructedScope<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T
    >(this ILogger logger, T obj, HciSettings settings)
    {
        ArgumentNullException.ThrowIfNull(logger);
        if (!settings.IncludeAddresses)
            return null;
        Dictionary<string, object?> dictionary = Deconstruct("Packet", obj).ToDictionary(StringComparer.Ordinal);

        return logger.BeginScope(dictionary);
    }
}
