// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: MIT

namespace System.Runtime.CompilerServices;

internal static class RuntimeCustomAttributes
{
    internal static void ApplySetter<T>(Action<T> setter, T value, string name)
    {
        try
        {
            setter(value);
        }
        catch (Exception exception)
        {
            throw new Reflection.CustomAttributeFormatException(
                "'" + name + "' property specified was not found.",
                new Reflection.TargetInvocationException(exception));
        }
    }

#if NETCRANE
    internal static Attribute? GetOne(
        Type target,
        Type attributeType,
        bool inherit) => null;

    internal static T? GetOne<T>(Type target, bool inherit)
        where T : Attribute => null;

    internal static Attribute[] GetMany(
        Type target,
        Type attributeType,
        bool inherit) => Array.Empty<Attribute>();

    internal static T[] GetMany<T>(Type target, bool inherit)
        where T : Attribute => Array.Empty<T>();

    internal static bool IsDefined(
        Type target,
        Type attributeType,
        bool inherit) => false;
#else
    internal static Attribute? GetOne(
        Type target,
        Type attributeType,
        bool inherit) => throw Unsupported();

    internal static T? GetOne<T>(Type target, bool inherit)
        where T : Attribute => throw Unsupported();

    internal static Attribute[] GetMany(
        Type target,
        Type attributeType,
        bool inherit) => throw Unsupported();

    internal static T[] GetMany<T>(Type target, bool inherit)
        where T : Attribute => throw Unsupported();

    internal static bool IsDefined(
        Type target,
        Type attributeType,
        bool inherit) => throw Unsupported();
#endif

    private static PlatformNotSupportedException Unsupported() => new(
        "Custom attribute queries must be resolved by the NetWasm compiler.");
}
