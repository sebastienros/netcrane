// Primitive contracts and algorithms in this file are adapted from the
// corresponding dotnet/runtime System.Private.CoreLib primitive sources.
// The upstream implementation is licensed under MIT.
// Copyright (c) .NET Foundation and Contributors.
//
// NetWasm retains the supported observable contracts while omitting generic
// math, globalization/provider, UTF-8/span formatting and runtime-only hooks.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace System
{
    [Serializable]
    [System.Runtime.CompilerServices.TypeForwardedFrom("mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089")]
    public abstract class ValueType
    {
        [MethodImpl(MethodImplOptions.InternalCall)]
        public override extern bool Equals(object? value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        public override extern int GetHashCode();

        public override string ToString() => GetType().ToString();
    }

    [Serializable]
    [System.Runtime.CompilerServices.TypeForwardedFrom("mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089")]
    public abstract class Enum : ValueType, IComparable, IConvertible, IFormattable, ISpanFormattable
    {
        // Enum storage is not an object graph in NetWasm. These narrow calls
        // are the managed/runtime boundary for the operations that need the
        // enum descriptor (underlying type, constants and names). The public
        // methods retain the normal BCL validation and overload surface while
        // the compiler supplies the storage and metadata operation.
        [Intrinsic]
        public override bool Equals(object? value) => InternalEquals(this, value);
        public override int GetHashCode() => InternalGetHashCode(this);
        public int CompareTo(object? value) => InternalCompareTo(this, value);

        public TypeCode GetTypeCode() => InternalGetTypeCode(this);

        [Intrinsic]
        public bool HasFlag(Enum flag)
        {
            if (flag == null)
            {
                throw new ArgumentNullException();
            }
            return InternalHasFlag(this, flag);
        }

        public override string ToString() => InternalToString(this, null, null);

        public string ToString(string? format) => InternalToString(this, format, null);

        public string ToString(IFormatProvider? provider) => InternalToString(this, null, provider);

        public string ToString(string? format, IFormatProvider? provider) =>
            InternalToString(this, format, provider);

        // Upstream's internal entry for formatting a value whose enum type a
        // generic caller does not constrain, such as an interpolated string
        // handler; NetWasm formats it as the enum's ISpanFormattable does.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryFormatUnconstrained<TEnum>(
            TEnum value,
            Span<char> destination,
            out int charsWritten,
            [System.Diagnostics.CodeAnalysis.StringSyntax(System.Diagnostics.CodeAnalysis.StringSyntaxAttribute.EnumFormat)] ReadOnlySpan<char> format = default) =>
            ((ISpanFormattable)value!).TryFormat(destination, out charsWritten, format, provider: null);

        bool ISpanFormattable.TryFormat(
            Span<char> destination,
            out int charsWritten,
            ReadOnlySpan<char> format,
            IFormatProvider? provider)
        {
            var text = format.Length switch
            {
                0 => InternalToString(this, null, null),
                1 when format[0] is 'D' or 'd' => InternalToString(this, "D", null),
                1 when format[0] is 'F' or 'f' => InternalToString(this, "F", null),
                1 when format[0] is 'G' or 'g' => InternalToString(this, "G", null),
                1 when format[0] is 'X' or 'x' => InternalToString(this, "X", null),
                _ => throw new FormatException(),
            };
            if (text.Length > destination.Length)
            {
                charsWritten = 0;
                return false;
            }

            for (var index = 0; index < text.Length; index++)
            {
                destination[index] = text[index];
            }
            charsWritten = text.Length;
            return true;
        }

        public static string Format(Type enumType, object value, string format) =>
            InternalFormat(ValidateEnumType(enumType), value, format);

        public static string? GetName(Type enumType, object value)
        {
            ArgumentNullException.ThrowIfNull(enumType);
            ArgumentNullException.ThrowIfNull(value);
            var valueType = value.GetType();
            var code = Type.GetTypeCode(valueType);
            if (code is not (TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or
                TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or
                TypeCode.UInt64 or TypeCode.Char))
                throw new ArgumentException("Value must be an enum or an integer type.", nameof(value));
            return EnumAlgorithms.GetName(InternalGetMetadata(ValidateEnumType(enumType)), ToUInt64(value, code));
        }

        // Adapted from upstream Enum.ToUInt64: signed values preserve their bits;
        // checked Convert.ToUInt64 would reject negative enum constants.
        private static ulong ToUInt64(object value, TypeCode code) => code switch
        {
            TypeCode.SByte => unchecked((ulong)(sbyte)value),
            TypeCode.Byte => (byte)value,
            TypeCode.Int16 => unchecked((ulong)(short)value),
            TypeCode.UInt16 => (ushort)value,
            TypeCode.Int32 => unchecked((ulong)(int)value),
            TypeCode.UInt32 => (uint)value,
            TypeCode.Int64 => unchecked((ulong)(long)value),
            TypeCode.UInt64 => (ulong)value,
            TypeCode.Char => (char)value,
            _ => throw new InvalidOperationException("Unknown enum underlying type."),
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static string? GetName<TEnum>(TEnum value) where TEnum : struct, Enum =>
            InternalGetName(value);

        public static string[] GetNames(Type enumType) => InternalGetNames(ValidateEnumType(enumType));

        public static string[] GetNames<TEnum>() where TEnum : struct, Enum =>
            InternalGetNames<TEnum>();

        public static Type GetUnderlyingType(Type enumType) =>
            InternalGetUnderlyingType(ValidateEnumType(enumType));

        public static Array GetValues(Type enumType) => InternalGetValues(ValidateEnumType(enumType), false);

        public static Array GetValuesAsUnderlyingType(Type enumType) =>
            InternalGetValues(ValidateEnumType(enumType), true);

        public static Array GetValuesAsUnderlyingType<TEnum>() where TEnum : struct, Enum =>
            InternalGetValuesAsUnderlyingType<TEnum>();

        public static TEnum[] GetValues<TEnum>() where TEnum : struct, Enum =>
            InternalGetValues<TEnum>();

        public static bool IsDefined(Type enumType, object value)
        {
            ArgumentNullException.ThrowIfNull(enumType);
            ArgumentNullException.ThrowIfNull(value);
            var underlying = GetUnderlyingType(enumType);
            var valueType = value.GetType();
            if (valueType.IsEnum)
            {
                if (valueType != enumType)
                    throw new ArgumentException("Enum and value must have the same type.");
                valueType = GetUnderlyingType(valueType);
            }
            if (value is string name)
                return Array.IndexOf(GetNames(enumType), name) >= 0;
            var code = Type.GetTypeCode(valueType);
            if (code is not (TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or
                TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or
                TypeCode.UInt64 or TypeCode.Char))
                throw new InvalidOperationException("Unknown enum underlying type.");
            if (underlying != valueType)
                throw new ArgumentException("Value must have the enum's underlying type.");
            return InternalIsDefined(enumType, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsDefined<TEnum>(TEnum value) where TEnum : struct, Enum =>
            InternalIsDefined(value);

        public static object Parse(Type enumType, ReadOnlySpan<char> value) =>
            Parse(enumType, value.ToString(), false);

        public static object Parse(Type enumType, ReadOnlySpan<char> value, bool ignoreCase) =>
            Parse(enumType, value.ToString(), ignoreCase);

        public static object Parse(Type enumType, string value) =>
            Parse(enumType, value, false);

        public static object Parse(Type enumType, string value, bool ignoreCase)
        {
            var raw = EnumAlgorithms.Parse(
                InternalGetMetadata(ValidateEnumType(enumType)), value, ignoreCase);
            return InternalToObject(enumType, raw);
        }

        public static TEnum Parse<TEnum>(ReadOnlySpan<char> value) where TEnum : struct =>
            Parse<TEnum>(value.ToString(), false);

        public static TEnum Parse<TEnum>(ReadOnlySpan<char> value, bool ignoreCase)
            where TEnum : struct => Parse<TEnum>(value.ToString(), ignoreCase);

        public static TEnum Parse<TEnum>(string value) where TEnum : struct =>
            Parse<TEnum>(value, false);

        public static TEnum Parse<TEnum>(string value, bool ignoreCase) where TEnum : struct
        {
            ThrowIfNotEnum<TEnum>(nameof(TEnum));
            var raw = EnumAlgorithms.Parse(InternalGetMetadata<TEnum>(), value, ignoreCase);
            return Runtime.CompilerServices.Unsafe.As<ulong, TEnum>(ref raw);
        }

        public static object ToObject(Type enumType, byte value) =>
            InternalToObject(ValidateEnumType(enumType), value);

        public static object ToObject(Type enumType, short value) =>
            InternalToObject(ValidateEnumType(enumType), value);

        public static object ToObject(Type enumType, int value) =>
            InternalToObject(ValidateEnumType(enumType), value);

        public static object ToObject(Type enumType, long value) =>
            InternalToObject(ValidateEnumType(enumType), value);

        public static object ToObject(Type enumType, object value) =>
            InternalToObject(ValidateEnumType(enumType), value);

        public static object ToObject(Type enumType, sbyte value) =>
            InternalToObject(ValidateEnumType(enumType), value);

        public static object ToObject(Type enumType, ushort value) =>
            InternalToObject(ValidateEnumType(enumType), value);

        public static object ToObject(Type enumType, uint value) =>
            InternalToObject(ValidateEnumType(enumType), value);

        public static object ToObject(Type enumType, ulong value) =>
            InternalToObject(ValidateEnumType(enumType), value);

        public static bool TryFormat<TEnum>(
            TEnum value,
            Span<char> destination,
            out int charsWritten,
            ReadOnlySpan<char> format = default(System.ReadOnlySpan<char>)) where TEnum : struct
        {
            // Upstream throws from typeof(TEnum).GetEnumUnderlyingType(), for enumType.
            ThrowIfNotEnum<TEnum>("enumType");
            var metadata = InternalGetMetadata<TEnum>();
            var view = new EnumMetadataView(metadata);
            var raw = GetRawValue(ref value, view.UnderlyingTypeCode);
            var text = EnumAlgorithms.Format(metadata, raw, format.ToString());
            if (text.Length > destination.Length)
            {
                charsWritten = 0;
                return false;
            }

            for (var index = 0; index < text.Length; index++)
            {
                destination[index] = text[index];
            }
            charsWritten = text.Length;
            return true;
        }

        public static bool TryParse(
            Type enumType,
            ReadOnlySpan<char> value,
            bool ignoreCase,
            out object? result) =>
            TryParse(enumType, value.ToString(), ignoreCase, out result);

        public static bool TryParse(
            Type enumType,
            ReadOnlySpan<char> value,
            out object? result) =>
            TryParse(enumType, value.ToString(), false, out result);

        public static bool TryParse(
            Type enumType,
            string? value,
            bool ignoreCase,
            out object? result)
        {
            var metadata = InternalGetMetadata(ValidateEnumType(enumType));
            if (!EnumAlgorithms.TryParse(metadata, value, ignoreCase, out var raw))
            {
                result = null;
                return false;
            }

            result = InternalToObject(enumType, raw);
            return true;
        }

        public static bool TryParse(Type enumType, string? value, out object? result) =>
            TryParse(enumType, value, false, out result);

        public static bool TryParse<TEnum>(
            ReadOnlySpan<char> value,
            bool ignoreCase,
            out TEnum result) where TEnum : struct =>
            TryParse(value.ToString(), ignoreCase, out result);

        public static bool TryParse<TEnum>(
            ReadOnlySpan<char> value,
            out TEnum result) where TEnum : struct =>
            TryParse(value.ToString(), false, out result);

        public static bool TryParse<TEnum>(
            string? value,
            bool ignoreCase,
            out TEnum result) where TEnum : struct =>
            TryParseManaged(value, ignoreCase, out result);

        public static bool TryParse<TEnum>(string? value, out TEnum result) where TEnum : struct =>
            TryParseManaged(value, false, out result);

        private static bool TryParseManaged<TEnum>(
            string? value,
            bool ignoreCase,
            out TEnum result) where TEnum : struct
        {
            // Not a parse failure, so it throws rather than returning false, as upstream does.
            ThrowIfNotEnum<TEnum>(nameof(TEnum));
            if (!EnumAlgorithms.TryParse(
                    InternalGetMetadata<TEnum>(), value, ignoreCase, out var raw))
            {
                result = default;
                return false;
            }

            result = Runtime.CompilerServices.Unsafe.As<ulong, TEnum>(ref raw);
            return true;
        }

        // Upstream's ValidateRuntimeType: a Type that names no enum is rejected
        // before its enum metadata, which it lacks, is read.
        private static Type ValidateEnumType(Type enumType)
        {
            ArgumentNullException.ThrowIfNull(enumType);
            if (!enumType.IsEnum)
            {
                throw new ArgumentException(SR.Arg_MustBeEnum, nameof(enumType));
            }
            return enumType;
        }

        // Members whose TEnum is constrained only to a struct, so it may name no enum.
        private static void ThrowIfNotEnum<TEnum>(string parameterName) where TEnum : struct
        {
            if (!typeof(TEnum).IsEnum)
            {
                throw new ArgumentException(SR.Arg_MustBeEnum, parameterName);
            }
        }

        private static ulong GetRawValue<TEnum>(ref TEnum value, int typeCode)
            where TEnum : struct => typeCode switch
            {
                1 or 2 => Runtime.CompilerServices.Unsafe.As<TEnum, byte>(ref value),
                3 or 4 or 9 => Runtime.CompilerServices.Unsafe.As<TEnum, ushort>(ref value),
                5 or 6 => Runtime.CompilerServices.Unsafe.As<TEnum, uint>(ref value),
                7 or 8 => Runtime.CompilerServices.Unsafe.As<TEnum, ulong>(ref value),
                _ => throw new InvalidOperationException(),
            };

        bool IConvertible.ToBoolean(IFormatProvider? provider) => InternalToBoolean(this);

        char IConvertible.ToChar(IFormatProvider? provider) => InternalToChar(this);

        sbyte IConvertible.ToSByte(IFormatProvider? provider) => InternalToSByte(this);

        byte IConvertible.ToByte(IFormatProvider? provider) => InternalToByte(this);

        short IConvertible.ToInt16(IFormatProvider? provider) => InternalToInt16(this);

        ushort IConvertible.ToUInt16(IFormatProvider? provider) => InternalToUInt16(this);

        int IConvertible.ToInt32(IFormatProvider? provider) => InternalToInt32(this);

        uint IConvertible.ToUInt32(IFormatProvider? provider) => InternalToUInt32(this);

        long IConvertible.ToInt64(IFormatProvider? provider) => InternalToInt64(this);

        ulong IConvertible.ToUInt64(IFormatProvider? provider) => InternalToUInt64(this);

        float IConvertible.ToSingle(IFormatProvider? provider) => InternalToSingle(this);

        double IConvertible.ToDouble(IFormatProvider? provider) => InternalToDouble(this);

        decimal IConvertible.ToDecimal(IFormatProvider? provider) => InternalToDecimal(this);

        DateTime IConvertible.ToDateTime(IFormatProvider? provider) => InternalToDateTime(this);

        object IConvertible.ToType(Type conversionType, IFormatProvider? provider) =>
            Convert.DefaultToType(this, conversionType, provider);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern nint InternalGetMetadata<TEnum>() where TEnum : struct;

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern nint InternalGetMetadata(Type enumType);

#if NETCRANE
        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern object InternalBoxEnum(Type enumType, ulong raw);

        private sealed class RawData { public byte Data; }

        private static ulong ReadBoxedRaw(Enum value, int typeCode)
        {
            ref byte data = ref Unsafe.As<RawData>(value).Data;
            return typeCode switch
            {
                1 or 2 => data,
                3 or 4 or 9 => Unsafe.As<byte, ushort>(ref data),
                5 or 6 => Unsafe.As<byte, uint>(ref data),
                7 or 8 => Unsafe.As<byte, ulong>(ref data),
                _ => throw new InvalidOperationException("Unknown enum underlying type."),
            };
        }

        private static bool InternalEquals(Enum value, object? other)
        {
            if (other is null) return false;
            Type t = value.GetType();
            if (t != other.GetType()) return false;
            int tc = new EnumMetadataView(InternalGetMetadata(t)).UnderlyingTypeCode;
            return ReadBoxedRaw(value, tc) == ReadBoxedRaw((Enum)other, tc);
        }

        private static int InternalGetHashCode(Enum value)
        {
            int tc = new EnumMetadataView(InternalGetMetadata(value.GetType())).UnderlyingTypeCode;
            ulong raw = ReadBoxedRaw(value, tc);
            return tc switch
            {
                1 => unchecked((sbyte)raw).GetHashCode(),
                2 => ((byte)raw).GetHashCode(),
                3 => unchecked((short)raw).GetHashCode(),
                4 => ((ushort)raw).GetHashCode(),
                5 => unchecked((int)raw).GetHashCode(),
                6 => ((uint)raw).GetHashCode(),
                7 => unchecked((long)raw).GetHashCode(),
                8 => raw.GetHashCode(),
                9 => ((char)raw).GetHashCode(),
                _ => unchecked((int)raw),
            };
        }

        private static int InternalCompareTo(Enum value, object? other)
        {
            if (other is null) return 1;
            Type t = value.GetType();
            if (t != other.GetType())
                throw new ArgumentException("Object must be the same type as the enum.");
            int tc = new EnumMetadataView(InternalGetMetadata(t)).UnderlyingTypeCode;
            ulong a = ReadBoxedRaw(value, tc);
            ulong b = ReadBoxedRaw((Enum)other, tc);
            return tc switch
            {
                1 => unchecked((sbyte)a).CompareTo(unchecked((sbyte)b)),
                2 => ((byte)a).CompareTo((byte)b),
                3 => unchecked((short)a).CompareTo(unchecked((short)b)),
                4 or 9 => ((ushort)a).CompareTo((ushort)b),
                5 => unchecked((int)a).CompareTo(unchecked((int)b)),
                6 => ((uint)a).CompareTo((uint)b),
                7 => unchecked((long)a).CompareTo(unchecked((long)b)),
                _ => a.CompareTo(b),
            };
        }

        private static TypeCode InternalGetTypeCode(Enum value)
        {
            int tc = new EnumMetadataView(InternalGetMetadata(value.GetType())).UnderlyingTypeCode;
            return tc switch
            {
                1 => TypeCode.SByte,
                2 => TypeCode.Byte,
                3 => TypeCode.Int16,
                4 => TypeCode.UInt16,
                5 => TypeCode.Int32,
                6 => TypeCode.UInt32,
                7 => TypeCode.Int64,
                8 => TypeCode.UInt64,
                9 => TypeCode.Char,
                _ => TypeCode.Int32,
            };
        }

        private static bool InternalHasFlag(Enum value, Enum flag)
        {
            Type t = value.GetType();
            if (t != flag.GetType())
                throw new ArgumentException("Enum and flag must have the same type.");
            int tc = new EnumMetadataView(InternalGetMetadata(t)).UnderlyingTypeCode;
            ulong v = ReadBoxedRaw(value, tc);
            ulong f = ReadBoxedRaw(flag, tc);
            return (v & f) == f;
        }

        private static string InternalToString(Enum value, string? format, IFormatProvider? provider)
        {
            nint meta = InternalGetMetadata(value.GetType());
            int tc = new EnumMetadataView(meta).UnderlyingTypeCode;
            return EnumAlgorithms.Format(meta, ReadBoxedRaw(value, tc), format);
        }

        private static string InternalFormat(Type enumType, object value, string format)
        {
            ArgumentNullException.ThrowIfNull(value);
            ArgumentNullException.ThrowIfNull(format);
            nint meta = InternalGetMetadata(enumType);
            var view = new EnumMetadataView(meta);
            ulong raw = value is Enum e ? ReadBoxedRaw(e, view.UnderlyingTypeCode) : ToUInt64(value, Type.GetTypeCode(value.GetType()));
            return EnumAlgorithms.Format(meta, raw, format);
        }

        private static string? InternalGetName(Type enumType, object value) => GetName(enumType, value);

        private static string? InternalGetName<TEnum>(TEnum value) where TEnum : struct, Enum
        {
            nint meta = InternalGetMetadata<TEnum>();
            var view = new EnumMetadataView(meta);
            return EnumAlgorithms.GetName(meta, GetRawValue(ref value, view.UnderlyingTypeCode));
        }

        private static string[] InternalGetNames(Type enumType) =>
            new EnumMetadataView(InternalGetMetadata(enumType)).Names.ToArray();

        private static string[] InternalGetNames<TEnum>() where TEnum : struct, Enum =>
            new EnumMetadataView(InternalGetMetadata<TEnum>()).Names.ToArray();

        private static Type InternalGetUnderlyingType(Type enumType)
        {
            int tc = new EnumMetadataView(InternalGetMetadata(enumType)).UnderlyingTypeCode;
            return tc switch
            {
                1 => typeof(sbyte),
                2 => typeof(byte),
                3 => typeof(short),
                4 => typeof(ushort),
                5 => typeof(int),
                6 => typeof(uint),
                7 => typeof(long),
                8 => typeof(ulong),
                9 => typeof(char),
                _ => typeof(int),
            };
        }

        private static Array CreateUnderlyingArray(int typeCode, ReadOnlySpan<ulong> vals)
        {
            switch (typeCode)
            {
                case 1: { var a = new sbyte[vals.Length]; for (int i = 0; i < vals.Length; i++) a[i] = unchecked((sbyte)vals[i]); return a; }
                case 2: { var a = new byte[vals.Length]; for (int i = 0; i < vals.Length; i++) a[i] = (byte)vals[i]; return a; }
                case 3: { var a = new short[vals.Length]; for (int i = 0; i < vals.Length; i++) a[i] = unchecked((short)vals[i]); return a; }
                case 4: { var a = new ushort[vals.Length]; for (int i = 0; i < vals.Length; i++) a[i] = (ushort)vals[i]; return a; }
                case 5: { var a = new int[vals.Length]; for (int i = 0; i < vals.Length; i++) a[i] = unchecked((int)vals[i]); return a; }
                case 6: { var a = new uint[vals.Length]; for (int i = 0; i < vals.Length; i++) a[i] = (uint)vals[i]; return a; }
                case 7: { var a = new long[vals.Length]; for (int i = 0; i < vals.Length; i++) a[i] = unchecked((long)vals[i]); return a; }
                case 8: { var a = new ulong[vals.Length]; for (int i = 0; i < vals.Length; i++) a[i] = vals[i]; return a; }
                case 9: { var a = new char[vals.Length]; for (int i = 0; i < vals.Length; i++) a[i] = (char)vals[i]; return a; }
                default: throw new InvalidOperationException("Unknown enum underlying type.");
            }
        }

        private static Array InternalGetValues(Type enumType, bool underlyingType)
        {
            var view = new EnumMetadataView(InternalGetMetadata(enumType));
            var vals = view.Values;
            if (underlyingType)
                return CreateUnderlyingArray(view.UnderlyingTypeCode, vals);
            var arr = Array.CreateInstance(enumType, vals.Length);
            for (int i = 0; i < vals.Length; i++)
                arr.SetValue(InternalBoxEnum(enumType, vals[i]), i);
            return arr;
        }

        private static Array InternalGetValuesAsUnderlyingType<TEnum>() where TEnum : struct, Enum
        {
            var view = new EnumMetadataView(InternalGetMetadata<TEnum>());
            return CreateUnderlyingArray(view.UnderlyingTypeCode, view.Values);
        }

        private static TEnum[] InternalGetValues<TEnum>() where TEnum : struct, Enum
        {
            var vals = new EnumMetadataView(InternalGetMetadata<TEnum>()).Values;
            var result = new TEnum[vals.Length];
            for (int i = 0; i < vals.Length; i++)
            {
                ulong raw = vals[i];
                result[i] = Unsafe.As<ulong, TEnum>(ref raw);
            }
            return result;
        }

        private static bool InternalIsDefined(Type enumType, object value)
        {
            var view = new EnumMetadataView(InternalGetMetadata(enumType));
            ulong raw = value is Enum e
                ? ReadBoxedRaw(e, view.UnderlyingTypeCode)
                : ToUInt64(value, Type.GetTypeCode(value.GetType()));
            var vals = view.Values;
            for (int i = 0; i < vals.Length; i++)
                if (vals[i] == raw) return true;
            return false;
        }

        private static bool InternalIsDefined<TEnum>(TEnum value) where TEnum : struct, Enum
        {
            var view = new EnumMetadataView(InternalGetMetadata<TEnum>());
            ulong raw = GetRawValue(ref value, view.UnderlyingTypeCode);
            var vals = view.Values;
            for (int i = 0; i < vals.Length; i++)
                if (vals[i] == raw) return true;
            return false;
        }

        private static object InternalToObject(Type enumType, object value)
        {
            ArgumentNullException.ThrowIfNull(value);
            ulong raw = value is Enum e
                ? ReadBoxedRaw(e, new EnumMetadataView(InternalGetMetadata(e.GetType())).UnderlyingTypeCode)
                : ToUInt64(value, Type.GetTypeCode(value.GetType()));
            return InternalBoxEnum(enumType, raw);
        }

        private static bool InternalToBoolean(Enum value) => ReadBoxedRaw(value, new EnumMetadataView(InternalGetMetadata(value.GetType())).UnderlyingTypeCode) != 0;
        private static char InternalToChar(Enum value) => Convert.ToChar(InternalToInt64(value));
        private static sbyte InternalToSByte(Enum value) => Convert.ToSByte(InternalToInt64(value));
        private static byte InternalToByte(Enum value) => Convert.ToByte(InternalToUInt64(value));
        private static short InternalToInt16(Enum value) => Convert.ToInt16(InternalToInt64(value));
        private static ushort InternalToUInt16(Enum value) => Convert.ToUInt16(InternalToUInt64(value));
        private static int InternalToInt32(Enum value)
        {
            int tc = new EnumMetadataView(InternalGetMetadata(value.GetType())).UnderlyingTypeCode;
            ulong raw = ReadBoxedRaw(value, tc);
            return tc switch
            {
                1 => unchecked((sbyte)raw),
                2 => (byte)raw,
                3 => unchecked((short)raw),
                4 or 9 => (ushort)raw,
                5 => unchecked((int)raw),
                6 => checked((int)(uint)raw),
                7 => checked((int)unchecked((long)raw)),
                _ => checked((int)raw),
            };
        }
        private static uint InternalToUInt32(Enum value)
        {
            int tc = new EnumMetadataView(InternalGetMetadata(value.GetType())).UnderlyingTypeCode;
            ulong raw = ReadBoxedRaw(value, tc);
            return tc switch
            {
                1 => checked((uint)unchecked((sbyte)raw)),
                2 => (byte)raw,
                3 => checked((uint)unchecked((short)raw)),
                4 or 9 => (ushort)raw,
                5 => checked((uint)unchecked((int)raw)),
                6 => (uint)raw,
                7 => checked((uint)unchecked((long)raw)),
                _ => checked((uint)raw),
            };
        }
        private static long InternalToInt64(Enum value)
        {
            int tc = new EnumMetadataView(InternalGetMetadata(value.GetType())).UnderlyingTypeCode;
            ulong raw = ReadBoxedRaw(value, tc);
            return tc switch
            {
                1 => unchecked((sbyte)raw),
                2 => (byte)raw,
                3 => unchecked((short)raw),
                4 or 9 => (ushort)raw,
                5 => unchecked((int)raw),
                6 => (uint)raw,
                7 => unchecked((long)raw),
                _ => checked((long)raw),
            };
        }
        private static ulong InternalToUInt64(Enum value)
        {
            int tc = new EnumMetadataView(InternalGetMetadata(value.GetType())).UnderlyingTypeCode;
            ulong raw = ReadBoxedRaw(value, tc);
            return tc switch
            {
                1 => checked((ulong)unchecked((sbyte)raw)),
                2 => (byte)raw,
                3 => checked((ulong)unchecked((short)raw)),
                4 or 9 => (ushort)raw,
                5 => checked((ulong)unchecked((int)raw)),
                6 => (uint)raw,
                7 => checked((ulong)unchecked((long)raw)),
                _ => raw,
            };
        }
        private static float InternalToSingle(Enum value) => Convert.ToSingle(InternalToInt64(value));
        private static double InternalToDouble(Enum value) => Convert.ToDouble(InternalToInt64(value));
        private static decimal InternalToDecimal(Enum value) => Convert.ToDecimal(InternalToInt64(value));
        private static DateTime InternalToDateTime(Enum value) => throw new InvalidCastException();
#else
        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern bool InternalEquals(Enum value, object? other);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int InternalGetHashCode(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int InternalCompareTo(Enum value, object? other);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern TypeCode InternalGetTypeCode(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern bool InternalHasFlag(Enum value, Enum flag);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern string InternalToString(
            Enum value, string? format, IFormatProvider? provider);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern string InternalFormat(Type enumType, object value, string format);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern string? InternalGetName(Type enumType, object value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern string? InternalGetName<TEnum>(TEnum value)
            where TEnum : struct, Enum;

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern string[] InternalGetNames(Type enumType);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern string[] InternalGetNames<TEnum>() where TEnum : struct, Enum;

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern Type InternalGetUnderlyingType(Type enumType);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern Array InternalGetValues(Type enumType, bool underlyingType);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern Array InternalGetValuesAsUnderlyingType<TEnum>()
            where TEnum : struct, Enum;

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern TEnum[] InternalGetValues<TEnum>() where TEnum : struct, Enum;

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern bool InternalIsDefined(Type enumType, object value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern bool InternalIsDefined<TEnum>(TEnum value)
            where TEnum : struct, Enum;

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern object InternalToObject(Type enumType, object value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern bool InternalToBoolean(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern char InternalToChar(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern sbyte InternalToSByte(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern byte InternalToByte(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern short InternalToInt16(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ushort InternalToUInt16(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int InternalToInt32(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern uint InternalToUInt32(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern long InternalToInt64(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong InternalToUInt64(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern float InternalToSingle(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern double InternalToDouble(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern decimal InternalToDecimal(Enum value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern DateTime InternalToDateTime(Enum value);
#endif
    }

    public struct Void
    {
    }




}
