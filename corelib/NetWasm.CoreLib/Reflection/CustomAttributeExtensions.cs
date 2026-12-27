// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: MIT

// Adapted from dotnet/runtime System.Reflection.CustomAttributeExtensions.
// The upstream implementation is licensed under MIT.

using System.Collections.Generic;
using System.Runtime.CompilerServices;
namespace System.Reflection;

public static partial class CustomAttributeExtensions
{
    public static Attribute? GetCustomAttribute(
        this MemberInfo element,
        Type attributeType) => GetCustomAttribute(element, attributeType, inherit: true);

    public static Attribute? GetCustomAttribute(
        this MemberInfo element,
        Type attributeType,
        bool inherit)
    {
        var filter = AttributeFilter(attributeType);
#if NETCRANE
        ArgumentNullException.ThrowIfNull(element);
        return element is Type t ? RuntimeCustomAttributes.GetOne(t, filter, inherit) : null;
#else
        return RuntimeCustomAttributes.GetOne(TypeTarget(element), filter, inherit);
#endif
    }

    public static T? GetCustomAttribute<T>(this MemberInfo element)
        where T : Attribute => GetCustomAttribute<T>(element, inherit: true);

    public static T? GetCustomAttribute<T>(this MemberInfo element, bool inherit)
        where T : Attribute
    {
#if NETCRANE
        ArgumentNullException.ThrowIfNull(element);
        return element is Type t ? RuntimeCustomAttributes.GetOne<T>(t, inherit) : null;
#else
        return RuntimeCustomAttributes.GetOne<T>(TypeTarget(element), inherit);
#endif
    }

    public static IEnumerable<Attribute> GetCustomAttributes(this MemberInfo element)
    {
#if NETCRANE
        ArgumentNullException.ThrowIfNull(element);
        return Array.Empty<Attribute>();
#else
        throw UnsupportedUnfiltered();
#endif
    }

    public static IEnumerable<Attribute> GetCustomAttributes(
        this MemberInfo element,
        bool inherit)
    {
#if NETCRANE
        ArgumentNullException.ThrowIfNull(element);
        return Array.Empty<Attribute>();
#else
        throw UnsupportedUnfiltered();
#endif
    }

    public static IEnumerable<Attribute> GetCustomAttributes(
        this MemberInfo element,
        Type attributeType) => GetCustomAttributesArray(
            element,
            attributeType,
            inherit: true);

    public static IEnumerable<Attribute> GetCustomAttributes(
        this MemberInfo element,
        Type attributeType,
        bool inherit)
    {
        var filter = AttributeFilter(attributeType);
#if NETCRANE
        ArgumentNullException.ThrowIfNull(element);
        return element is Type t ? RuntimeCustomAttributes.GetMany(t, filter, inherit) : Array.Empty<Attribute>();
#else
        return RuntimeCustomAttributes.GetMany(TypeTarget(element), filter, inherit);
#endif
    }

    public static IEnumerable<T> GetCustomAttributes<T>(this MemberInfo element)
        where T : Attribute => GetCustomAttributes<T>(element, inherit: true);

    public static IEnumerable<T> GetCustomAttributes<T>(
        this MemberInfo element,
        bool inherit)
        where T : Attribute
    {
#if NETCRANE
        ArgumentNullException.ThrowIfNull(element);
        return element is Type t ? RuntimeCustomAttributes.GetMany<T>(t, inherit) : Array.Empty<T>();
#else
        return RuntimeCustomAttributes.GetMany<T>(TypeTarget(element), inherit);
#endif
    }

    public static bool IsDefined(this MemberInfo element, Type attributeType) =>
        IsDefined(element, attributeType, inherit: true);

    public static bool IsDefined(
        this MemberInfo element,
        Type attributeType,
        bool inherit)
    {
        var filter = AttributeFilter(attributeType);
#if NETCRANE
        ArgumentNullException.ThrowIfNull(element);
        return element is Type t && RuntimeCustomAttributes.IsDefined(t, filter, inherit);
#else
        return RuntimeCustomAttributes.IsDefined(TypeTarget(element), filter, inherit);
#endif
    }

    internal static Attribute[] GetCustomAttributesArray(
        MemberInfo element,
        Type attributeType,
        bool inherit)
    {
        var filter = AttributeFilter(attributeType);
#if NETCRANE
        ArgumentNullException.ThrowIfNull(element);
        return element is Type t ? RuntimeCustomAttributes.GetMany(t, filter, inherit) : Array.Empty<Attribute>();
#else
        return RuntimeCustomAttributes.GetMany(TypeTarget(element), filter, inherit);
#endif
    }

    private static Type TypeTarget(MemberInfo element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element as Type ?? throw new PlatformNotSupportedException(
            "Custom attribute queries are supported only for statically bounded type targets.");
    }

    // As upstream's Attribute statics check it (the extensions call them): a filter neither Attribute nor derived from it
    // is an ArgumentException.
    private static Type AttributeFilter(Type attributeType)
    {
        ArgumentNullException.ThrowIfNull(attributeType);
        if (!attributeType.IsSubclassOf(typeof(Attribute)) && attributeType != typeof(Attribute))
        {
            throw new ArgumentException(System.SR.Argument_MustHaveAttributeBaseClass);
        }
        return attributeType;
    }

    private static PlatformNotSupportedException UnsupportedUnfiltered() => new(
        "Unfiltered custom attribute enumeration is not supported. Specify one attribute type.");
}
