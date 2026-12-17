#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace FruitsDevUtils.Data;

/// <summary>
/// A class that allows the easy serialization/deserialization of objects of most types/classes.
/// 
/// NOTICE: 
/// Dictionary comparers are NOT preserved during serialization/deserialization.
/// This means that deserialized dictionaries ALWAYS use their default comparer.
/// Dictionaries using custom comparers may behave differently after deserialization.
/// </summary>
public static class BinarySerializer
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private const int MaxDepth = 256;
    private const int MaxObjects = 1_048_576;
    private const int MaxTotalElements = 1_048_576;
    private const int MaxTypeNameBytes = 16 * 1024;
    private const int MaxStringBytes = 16 * 1024 * 1024;
    private const int MaxSerializedBytes = 64 * 1024 * 1024;
    private const int MaxArrayRank = 32;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static void EnsureTypeAllowed(Type type, ReadContext context)
    {
        if (context.TypeFilter != null && !context.TypeFilter(type))
        {
            throw new InvalidDataException($"Deserialization of type {type} is not permitted.");
        }
    }

    private static void ValidateRuntimeType(Type type)
    {
        if (
            type.IsInterface ||
            type.IsAbstract ||
            type.ContainsGenericParameters ||
            type.IsPointer ||
            type.IsByRef ||
            type.IsByRefLike ||
            typeof(Delegate).IsAssignableFrom(type)
           )
        {
            throw new InvalidDataException($"Unsupported runtime type: {type}");
        }
    }

    private static object RegisterReference(int id, object value, ReadContext context)
    {
        if (id >= 0)
        {
            context.References.Add(id, value);
        }

        return value;
    }

    private static void WriteTypeName(BinaryWriter writer, string typeName)
    {
        byte[] data = StrictUtf8.GetBytes(typeName);

        if (data.Length > MaxTypeNameBytes)
        {
            throw new InvalidDataException("Type name is too large.");
        }

        writer.Write(data.Length);
        writer.Write(data);
    }

    private static string ReadTypeName(BinaryReader reader)
    {
        int length = reader.ReadInt32();

        if (length <= 0 || length > MaxTypeNameBytes)
        {
            throw new InvalidDataException("Invalid type name length.");
        }

        byte[] data = reader.ReadBytes(length);

        if (data.Length != length)
        {
            throw new EndOfStreamException();
        }

        try
        {
            return StrictUtf8.GetString(data);
        }
        catch (DecoderFallbackException err)
        {
            throw new InvalidDataException("Invalid UTF-8 type name.", err);
        }
    }

    /// <summary>
    /// Serializes an object of type/class T into a byte array.
    /// </summary>
    /// <typeparam name="T">The type/class to serialize from.</typeparam>
    /// <param name="obj">The object to serialize.</param>
    /// <returns></returns>
    public static byte[] Serialize<T>(T obj)
    {
        using var ms = new BoundedMemoryStream(MaxSerializedBytes);
        using var writer = new BinaryWriter(ms);

        var context = new WriteContext();

        WriteValue(writer, typeof(T), obj, context, 0);

        return ms.ToArray();
    }

    /// <summary>
    /// Deserializes a byte array into type/class T.
    /// </summary>
    /// <typeparam name="T">The type to deserialize to.</typeparam>
    /// <param name="bytes">The previously serialized byte array.</param>
    /// <param name="typeFilter">
    /// An optional type filter that restricts which runtime types may be deserialized/
    /// This is NOT a complete security boundary.
    /// </param>
    /// <returns></returns>
    /// <exception cref="InvalidDataException"></exception>
    public static T? Deserialize<T>(byte[] bytes, Func<Type, bool>? typeFilter = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);

        if (bytes.Length > MaxSerializedBytes)
        {
            throw new InvalidDataException("Input data is too large.");
        }

        using var ms = new MemoryStream(bytes);
        using var reader = new BinaryReader(ms);

        var context = new ReadContext(typeFilter);

        object? result = ReadValue(reader, typeof(T), context, 0);

        if (ms.Position != ms.Length)
        {
            throw new InvalidDataException("Unexpected trailing data");
        }

        return (T?)result;
    }

    private static void WriteValue(BinaryWriter writer, Type type, object? value, WriteContext context, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new InvalidDataException("Maximum nesting depth exceeded");
        }

        Type? nullableType = Nullable.GetUnderlyingType(type);

        if (nullableType != null)
        {
            bool hasValue = value != null;
            writer.Write(hasValue);

            if (hasValue)
            {
                WriteValue(writer, nullableType, value, context, depth + 1);
            }

            return;
        }

        int id = -1;

        if (!type.IsValueType)
        {
            if (value == null)
            {
                writer.Write((byte)0);
                return;
            }

            if (context.References.TryGetValue(value, out int existingId))
            {
                writer.Write((byte)1);
                writer.Write(existingId);
                return;
            }

            if (context.NextId >= MaxObjects)
            {
                throw new InvalidDataException("Maximum object count exceeded");
            }

            Type runtimeType = value.GetType();
            ValidateRuntimeType(runtimeType);

            if (!type.IsAssignableFrom(runtimeType))
            {
                throw new InvalidDataException("Runtime type is not assignable to the declared type.");
            }

            id = context.NextId++;
            context.References.Add(value, id);

            writer.Write((byte)2);
            writer.Write(id);

            bool hasDifferentRuntimeType = runtimeType != type;
            writer.Write(hasDifferentRuntimeType);

            if (hasDifferentRuntimeType)
            {
                string typeName = runtimeType.AssemblyQualifiedName ?? throw new InvalidOperationException("Could not determine runtime name type.");

                WriteTypeName(writer, typeName);
            }

            type = runtimeType;
        }
        else
        {
            ValidateRuntimeType(type);
            
            if (value == null)
            {
                throw new InvalidDataException($"Can not serialize null as {type}.");
            }
        }

        if (type.IsEnum)
        {
            Type underlyingType = Enum.GetUnderlyingType(type);

            WriteValue(writer, underlyingType, Convert.ChangeType(value, underlyingType), context, depth + 1);
            return;
        }

        switch(Type.GetTypeCode(type))
        {
            case TypeCode.Boolean:
                writer.Write((bool)value!);
                return;
            case TypeCode.Byte:
                writer.Write((byte)value!);
                return;
            case TypeCode.SByte:
                writer.Write((sbyte)value!);
                return;
            case TypeCode.Int16:
                writer.Write((short)value!);
                return;
            case TypeCode.UInt16:
                writer.Write((ushort)value!);
                return;
            case TypeCode.Int32:
                writer.Write((int)value!);
                return;
            case TypeCode.UInt32:
                writer.Write((uint)value!);
                return;
            case TypeCode.Int64:
                writer.Write((long)value!);
                return;
            case TypeCode.UInt64:
                writer.Write((ulong)value!);
                return;
            case TypeCode.Single:
                writer.Write((float)value!);
                return;
            case TypeCode.Double:
                writer.Write((double)value!);
                return;
            case TypeCode.Char:
                writer.Write((ushort)(char)value!);
                return;
            case TypeCode.String:
                string str = (string)value!;
                int byteCount = StrictUtf8.GetByteCount(str);

                if (byteCount > MaxStringBytes)
                {
                    throw new InvalidDataException("String is too large.");
                }

                byte[] data = StrictUtf8.GetBytes((string)str);

                writer.Write(data.Length);
                writer.Write(data);
                return;
            case TypeCode.Decimal:
                foreach (int part in decimal.GetBits((decimal)value!))
                {
                    writer.Write(part);
                }

                return;
            case TypeCode.DateTime:
                var date = (DateTime)value!;

                writer.Write(date.Ticks);
                writer.Write((byte)date.Kind);

                return;
        }

        if (type == typeof(Guid))
        {
            writer.Write(((Guid)value!).ToByteArray());
            return;
        }

        if (type.IsArray)
        {
            Array array = (Array)value!;
            Type elementType = type.GetElementType()!;

            int rank = array.Rank;

            if (rank > MaxArrayRank)
            {
                throw new InvalidDataException("Maximum array rank exceeded");
            }

            writer.Write(rank);

            int[] lengths = new int[rank];
            int[] lowerBounds = new int[rank];

            for (int i = 0; i < rank; i++)
            {
                lengths[i] = array.GetLength(i);
                lowerBounds[i] = array.GetLowerBound(i);

                writer.Write(lengths[i]);
                writer.Write(lowerBounds[i]);
            }

            context.ConsumeElements(array.Length);

            int[] indices = (int[])lowerBounds.Clone();

            for (int i = 0; i < array.Length; i++)
            {
                WriteValue(writer, elementType, array.GetValue(indices), context, depth + 1);

                if (i != array.Length - 1)
                {
                    AdvanceIndices(indices, lowerBounds, lengths);
                }
            }

            return;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
        {
            IList list = (IList)value!;

            context.ConsumeElements(list.Count);

            Type elementType = type.GetGenericArguments()[0];

            writer.Write(list.Count);

            for (int i = 0; i < list.Count; i++)
            {
                WriteValue(writer, elementType, list[i], context, depth + 1);
            }

            return;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            IDictionary dictionary = (IDictionary)value!;

            context.ConsumeElements(dictionary.Count);

            Type[] arguments = type.GetGenericArguments();

            Type keyType = arguments[0];
            Type valueType = arguments[1];

            //Default comparer should be checked here somehow

            writer.Write(dictionary.Count);

            foreach (DictionaryEntry entry in dictionary)
            {
                WriteValue(writer, keyType, entry.Key, context, depth + 1);
                WriteValue(writer, valueType, entry.Value, context, depth + 1);
            }

            return;
        }

        foreach(FieldInfo field in GetFields(type))
        {
            WriteValue(writer, field.FieldType, field.GetValue(value), context, depth + 1);
        }
    }

    private static object? ReadValue(BinaryReader reader, Type type, ReadContext context, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new InvalidDataException("Maximum nesting depth exceeded.");
        }

        Type? nullableType = Nullable.GetUnderlyingType(type);

        if (nullableType != null)
        {
            if (!reader.ReadBoolean())
            {
                return null;
            }

            return ReadValue(reader, nullableType, context, depth + 1);
        }

        int id = -1;

        if (!type.IsValueType)
        {
            byte marker = reader.ReadByte();

            if (marker == 0)
            {
                return null;
            }

            if (marker != 1 && marker != 2)
            {
                throw new InvalidDataException("Invalid reference marker");
            }

            id = reader.ReadInt32();

            if (id < 0)
            {
                throw new InvalidDataException("Invalid reference id.");
            }

            if (marker == 1)
            {
                if (!context.References.TryGetValue(id, out object? existing))
                {
                    throw new InvalidDataException("Unknown reference ID");
                }

                if (!type.IsInstanceOfType(existing))
                {
                    throw new InvalidDataException("Referenced object has an incompatible type");
                }

                return existing;
            }

            if (id != context.NextId)
            {
                throw new InvalidDataException("Unexpected reference ID.");
            }

            if (context.NextId >= MaxObjects)
            {
                throw new InvalidDataException("Maximum object count exceeded.");
            }

            context.NextId++;

            bool hasDifferentRuntimeType = reader.ReadBoolean();

            if (hasDifferentRuntimeType)
            {
                string typeName = ReadTypeName(reader);

                Type? runtimeType = Type.GetType(typeName, throwOnError: false);

                if (runtimeType == null)
                {
                    throw new InvalidDataException($"Could not resolve runtime type: {typeName}");
                }

                if (!type.IsAssignableFrom(runtimeType))
                {
                    throw new InvalidDataException("Runtime type is not assignable to the declared type.");
                }

                type = runtimeType;
            }

            ValidateRuntimeType(type);
        } else
        {
            ValidateRuntimeType(type);
        }

        EnsureTypeAllowed(type, context);

        if (type.IsEnum)
        {
            object underlying = ReadValue(reader, Enum.GetUnderlyingType(type), context, depth + 1)!;
            return RegisterReference(id, Enum.ToObject(type, underlying), context);
        }

        switch (Type.GetTypeCode(type))
        {
            case TypeCode.Boolean:
                return RegisterReference(id, reader.ReadBoolean(), context);
            case TypeCode.Byte:
                return RegisterReference(id, reader.ReadByte(), context);
            case TypeCode.SByte:
                return RegisterReference(id, reader.ReadSByte(), context);
            case TypeCode.Int16:
                return RegisterReference(id, reader.ReadInt16(), context);
            case TypeCode.UInt16:
                return RegisterReference(id, reader.ReadUInt16(), context);
            case TypeCode.Int32:
                return RegisterReference(id, reader.ReadInt32(), context);
            case TypeCode.UInt32:
                return RegisterReference(id, reader.ReadUInt32(), context);
            case TypeCode.Int64:
                return RegisterReference(id, reader.ReadInt64(), context);
            case TypeCode.UInt64:
                return RegisterReference(id, reader.ReadUInt64(), context);
            case TypeCode.Single:
                return RegisterReference(id, reader.ReadSingle(), context);
            case TypeCode.Double:
                return RegisterReference(id, reader.ReadDouble(), context);
            case TypeCode.Char:
                return RegisterReference(id, (char)reader.ReadUInt16(), context);
            case TypeCode.String:
                int length = reader.ReadInt32();

                if (length < 0 || length > MaxStringBytes)
                {
                    throw new InvalidDataException("Invalid string length.");
                }

                byte[] data = reader.ReadBytes(length);

                if (data.Length != length)
                {
                    throw new EndOfStreamException();
                }

                string value;

                try
                {
                     value = StrictUtf8.GetString(data);
                }
                catch (DecoderFallbackException err)
                {
                    throw new InvalidDataException("Invalid UTF-8 string.", err);
                }

                return RegisterReference(id, value, context);
            case TypeCode.Decimal:
                decimal value1;

                try
                {
                    value1 = new Decimal(new[]
                    {
                        reader.ReadInt32(),
                        reader.ReadInt32(),
                        reader.ReadInt32(),
                        reader.ReadInt32(),
                    });
                }
                catch(ArgumentException err)
                {
                    throw new InvalidDataException("Invalid decimal flags.", err);
                }

                return RegisterReference(id, value1, context);
            case TypeCode.DateTime:
                long ticks = reader.ReadInt64();
                byte kind = reader.ReadByte();

                if (kind > (byte)DateTimeKind.Local)
                {
                    throw new InvalidDataException("Invalid DateTime kind.");
                }

                DateTime value2;

                try
                {
                    value2 = new DateTime(ticks, (DateTimeKind)kind);
                }
                catch(ArgumentOutOfRangeException err)
                {
                    throw new InvalidDataException("Invalid DateTime ticks", err);
                }

                return RegisterReference(id, value2, context);
        }

        if (type == typeof(Guid))
        {
            byte[] data = reader.ReadBytes(16);

            if (data.Length != 16)
            {
                throw new EndOfStreamException();
            }

            return RegisterReference(id, new Guid(data), context);
        }

        if (type.IsArray)
        {
            int rank = reader.ReadInt32();

            if (rank != type.GetArrayRank() || rank < 1 || rank > MaxArrayRank)
            {
                throw new InvalidDataException("Invalid array rank.");
            }

            int[] lengths = new int[rank];
            int[] lowerBounds = new int[rank];

            int totalElements = 1;

            for (int i = 0; i < rank; i++)
            {
                lengths[i] = reader.ReadInt32();
                lowerBounds[i] = reader.ReadInt32();

                if (lengths[i] < 0 || lengths[i] > MaxTotalElements)
                {
                    throw new InvalidDataException("Invalid array length.");
                }

                try
                {
                    totalElements = checked(totalElements * lengths[i]);
                }
                catch (OverflowException err)
                {
                    throw new InvalidDataException("Array element count overflowed.", err);
                }

                long upperExclusive = (long)lowerBounds[i] + lengths[i];

                if (upperExclusive > (long)int.MaxValue + 1 || upperExclusive < int.MinValue)
                {
                    throw new InvalidDataException("Invalid array bounds.");
                }
            }

            context.ConsumeElements(totalElements);

            Type elementType = type.GetElementType()!;

            Array array =  rank == 1 && lowerBounds[0] == 0 ? Array.CreateInstance(elementType, lengths[0]) : Array.CreateInstance(elementType, lengths, lowerBounds);
            context.References.Add(id, array);

            int[] indices = (int[])lowerBounds.Clone();

            for (int i = 0; i < array.Length; i++)
            {
                array.SetValue(ReadValue(reader, elementType, context, depth + 1), indices);

                if (i != array.Length - 1)
                {
                    AdvanceIndices(indices, lowerBounds, lengths);
                }
            }

            return array;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
        {
            int count = reader.ReadInt32();

            context.ConsumeElements(count);

            Type elementType = type.GetGenericArguments()[0];

            var list = (IList)Activator.CreateInstance(type, true)!;

            context.References.Add(id, list);

            for (int i = 0; i < count; i++)
            {
                list.Add(ReadValue(reader, elementType, context, depth + 1));
            }

            return list;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            int count = reader.ReadInt32();

            context.ConsumeElements(count);

            Type[] arguments = type.GetGenericArguments();

            Type keyType = arguments[0];
            Type valueType = arguments[1];

            var dictionary = (IDictionary)Activator.CreateInstance(type, true)!;

            context.References.Add(id, dictionary);

            for (int i = 0; i < count; i++)
            {
                object? key = ReadValue(reader, keyType, context, depth + 1);
                object? value = ReadValue(reader, valueType, context, depth + 1);

                if (key == null)
                {
                    throw new InvalidDataException("Dictionary keys cannot be null.");
                }

                try
                {
                    dictionary.Add(key, value);
                }
                catch (ArgumentException err)
                {
                    throw new InvalidDataException("Duplicate or invalid dictionary key.", err);
                }
            }

            return dictionary;
        }

        object obj = Activator.CreateInstance(type, true) ?? throw new InvalidDataException($"Could not create an instance of {type}.");

        if (id >= 0)
        {
            context.References.Add(id, obj);
        }

        foreach (FieldInfo field in GetFields(type))
        {
            field.SetValue(obj, ReadValue(reader, field.FieldType, context, depth + 1));
  
        }

        return obj;
    }

    private static void AdvanceIndices(int[] indices, int[] lowerBounds, int[] lengths)
    {
        for (int d = indices.Length - 1; d >= 0; d--)
        {
            long next = (long)indices[d] + 1;

            if (next < (long)lowerBounds[d] + lengths[d])
            {
                indices[d] = (int)next;
                return;
            }

            indices[d] = lowerBounds[d];
        }
    }

    private static FieldInfo[] GetFields(Type type)
    {
        var hierarchy = new System.Collections.Generic.Stack<Type>();

        for (var t = type; t != null; t = t.BaseType)
        {
            hierarchy.Push(t);
        }

        return hierarchy.SelectMany(t => t.GetFields(Flags)).Where(f => !f.IsStatic && !f.IsNotSerialized).OrderBy(f => f.MetadataToken).ToArray();
    }
    
    private sealed class BoundedMemoryStream: MemoryStream
    {
        private readonly long _maxLength;

        public BoundedMemoryStream(long maxLength)
        {
            _maxLength = maxLength;
        }

        private void CheckWrite(int count)
        {
            if (count < 0 || Position > _maxLength - count)
            {
                throw new InvalidDataException("Serialized data is too large.");
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            CheckWrite(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            CheckWrite(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            CheckWrite(1);
            base.WriteByte(value);
        }

        public override void SetLength(long value)
        {
            if (value > _maxLength)
            {
                throw new InvalidDataException("Serialized data is too large");
            }

            base.SetLength(value);
        }
    }

    public sealed class ReferenceComparer: IEqualityComparer<object>
    {
        public static readonly ReferenceComparer Instance = new();

        public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
        public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }

    public sealed class WriteContext
    {
        public Dictionary<object, int> References { get; } = new(ReferenceComparer.Instance);
        public int NextId { get; set; }
        public int TotalElements { get; private set; }

        public void ConsumeElements(int count)
        {
            if (count < 0 || count > MaxTotalElements - TotalElements)
            {
                throw new InvalidDataException("Maximum total element count exceeded.");
            }

            TotalElements += count;
        }
    }

    public sealed class ReadContext
    {
        public Dictionary<int, object> References { get; } = new();
        public int NextId { get; set; }
        public Func<Type, bool>? TypeFilter { get; }

        public int TotalElements { get; private set; }

        public void ConsumeElements(int count)
        {
            if (count < 0 || count > MaxTotalElements - TotalElements)
            {
                throw new InvalidDataException("Maximum total element count exceeded.");
            }

            TotalElements += count;
        }

        public ReadContext(Func<Type, bool>? typeFilter = null)
        {
            TypeFilter = typeFilter;
        }
    }
}
