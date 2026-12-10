using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace SoulsFormats
{
    /// <summary>
    /// Reads Bloodborne FXR version 2 calls and their ordered parameters.
    /// </summary>
    public sealed class FXR2 : SoulsFile<FXR2>
    {
        private const int HeaderSize = 0x28;
        private const uint EffectRootNode = 133;

        /// <summary>
        /// The effect ID stored in a recognized root node, when present.
        /// </summary>
        public uint? EffectId { get; private set; }

        /// <summary>
        /// Calls in node table order. A call ID can occur more than once.
        /// </summary>
        public IReadOnlyList<Call> Calls { get; private set; } = Array.Empty<Call>();

        /// <summary>
        /// Finds calls of the specified kind with the given ID.
        /// </summary>
        public IEnumerable<Call> FindCalls(CallKind kind, ulong id)
        {
            foreach (Call call in Calls)
            {
                if (call.Kind == kind && call.Id == id)
                    yield return call;
            }
        }

        protected override bool Is(BinaryReaderEx br)
        {
            return br.Length >= 8 && br.GetASCII(0, 4) == "FXR\0"
                && br.GetUInt16(4) == 0 && br.GetUInt16(6) == 2;
        }

        protected override void Read(BinaryReaderEx br)
        {
            br.BigEndian = false;
            if (br.Length < HeaderSize || !Is(br))
                throw new InvalidDataException("Expected a little-endian FXR version 2 header.");

            // The first table lists pointer slots, while the following table lists node locations.
            br.Position = 8;
            long rootOffset = br.ReadInt64();
            long tableOffset = br.ReadUInt32();
            int relocationCount = br.ReadInt32();
            int nodeCount = br.ReadInt32();
            if (relocationCount < 0 || nodeCount <= 0)
                throw new InvalidDataException("Invalid FXR2 table counts.");
            CheckRange(tableOffset, ((long)relocationCount + nodeCount) * 8, HeaderSize, br.Length);

            br.Position = tableOffset;
            var relocations = new HashSet<long>();
            for (int i = 0; i < relocationCount; i++)
            {
                long slot = br.ReadInt64();
                CheckRange(slot, 8, 0, tableOffset);
                CheckRange(br.GetInt64(slot), 1, 1, tableOffset);
                if (!relocations.Add(slot))
                    throw new InvalidDataException("Duplicate FXR2 relocation slot.");
            }

            var nodeTypes = new Dictionary<long, uint>();
            var callOffsets = new List<long>();
            for (int i = 0; i < nodeCount; i++)
            {
                long offset = br.ReadInt64();
                CheckRange(offset, 4, HeaderSize, tableOffset);
                uint type = br.GetUInt32(offset);
                if (!nodeTypes.TryAdd(offset, type))
                    throw new InvalidDataException("Duplicate FXR2 node offset.");
                if (type == (uint)CallKind.Effect || type == (uint)CallKind.Action)
                    callOffsets.Add(offset);
            }

            // Root IDs are identified for the observed effect root node type.
            if (!nodeTypes.TryGetValue(rootOffset, out uint rootType))
                throw new InvalidDataException("The FXR2 root is absent from the node table.");
            if (rootType == EffectRootNode)
            {
                CheckRange(rootOffset, 12, HeaderSize, tableOffset);
                EffectId = br.GetUInt32(rootOffset + 8);
            }

            var calls = new List<Call>(callOffsets.Count);
            foreach (long offset in callOffsets)
                calls.Add(ReadCall(br, offset, (CallKind)nodeTypes[offset], tableOffset, relocations, nodeTypes));
            Calls = calls.AsReadOnly();
        }

        // A call's first container count covers all parameter pointers, including the suffix.
        private static Call ReadCall(BinaryReaderEx br, long offset, CallKind kind, long tableOffset,
            HashSet<long> relocations, Dictionary<long, uint> nodeTypes)
        {
            CheckRange(offset, 0x20, HeaderSize, tableOffset);
            ulong id = br.GetUInt64(offset + 8);
            long container = br.GetInt64(offset + 0x10);
            if (container == 0)
                return new Call(kind, id, offset, 0, Array.Empty<Parameter>());

            CheckRange(container, 0x10, HeaderSize, tableOffset);
            long parameterTable = br.GetInt64(container);
            int count = br.GetInt32(container + 8);
            int secondaryCount = br.GetInt32(container + 0xC);
            if (secondaryCount < 0 || secondaryCount > count)
                throw new InvalidDataException("Invalid FXR2 parameter counts.");
            if (count == 0)
                return new Call(kind, id, offset, secondaryCount, Array.Empty<Parameter>());

            CheckRange(parameterTable, (long)count * 8, HeaderSize, tableOffset);
            var parameters = new Parameter[count];
            for (int i = 0; i < count; i++)
            {
                long slot = parameterTable + (long)i * 8;
                if (!relocations.Contains(slot))
                    throw new InvalidDataException("An FXR2 parameter pointer is missing from the relocation table.");

                long node = br.GetInt64(slot);
                if (!nodeTypes.TryGetValue(node, out uint type))
                    throw new InvalidDataException("An FXR2 parameter points outside the node table.");

                ParameterRole role = IdentifyParameter(kind, id, i, type);
                parameters[i] = ReadParameter(br, node, type, role, tableOffset);
            }

            return new Call(kind, id, offset, secondaryCount, Array.AsReadOnly(parameters));
        }

        // FXR2 has its own node tags even when the value forms also occur in FXR1 or FXR3.
        private static Parameter ReadParameter(BinaryReaderEx br, long node, uint type, ParameterRole role, long tableOffset)
        {
            switch (type)
            {
                case 1:
                    CheckRange(node, 12, HeaderSize, tableOffset);
                    return new Parameter(type, node, role, node + 8, int32Value: br.GetInt32(node + 8));
                case 7:
                    CheckRange(node, 12, HeaderSize, tableOffset);
                    return new Parameter(type, node, role, node + 8, float32Value: br.GetSingle(node + 8));
                case 19:
                    CheckRange(node, 0x1C, HeaderSize, tableOffset);
                    long valuesOffset = br.GetInt64(node + 0x10);
                    int keyCount = br.GetInt32(node + 0x18);
                    if (keyCount == 0)
                        return new Parameter(type, node, role);
                    CheckRange(valuesOffset, (long)keyCount * 16, HeaderSize, tableOffset);
                    var values = new Vector4[keyCount];
                    br.Position = valuesOffset;
                    for (int i = 0; i < keyCount; i++)
                        values[i] = br.ReadVector4();
                    return new Parameter(type, node, role, valuesOffset, vector4Values: Array.AsReadOnly(values));
                default:
                    return new Parameter(type, node, role);
            }
        }

        // Interpret only the tested call, index, and node type combinations.
        private static ParameterRole IdentifyParameter(CallKind kind, ulong id, int index, uint type)
        {
            if (kind == CallKind.Effect && id == 2117 && type == 1 && (index == 5 || index == 6))
                return ParameterRole.DrawDistance;
            if (kind == CallKind.Action && id == 24 && type == 19 && (index == 0 || index == 1))
                return ParameterRole.LightColorCurve;
            return ParameterRole.Unknown;
        }

        private static void CheckRange(long offset, long size, long minimum, long end)
        {
            if (offset < minimum || size < 0 || offset > end || size > end - offset)
                throw new InvalidDataException($"FXR2 data at offset 0x{offset:X} is outside the expected range.");
        }

        /// <summary>
        /// FXR2 node tags used for calls.
        /// </summary>
        public enum CallKind : uint
        {
            /// <summary>An effect call.</summary>
            Effect = 37,

            /// <summary>An action call.</summary>
            Action = 38,
        }

        /// <summary>
        /// Observed behavior of identified parameters.
        /// </summary>
        public enum ParameterRole
        {
            /// <summary>A parameter whose role has not been determined.</summary>
            Unknown,

            /// <summary>A parameter associated with visible draw distance. The individual role and units are unresolved.</summary>
            DrawDistance,

            /// <summary>A color curve whose RGB components affect emitted brightness.</summary>
            LightColorCurve,
        }

        /// <summary>
        /// One effect or action call in the node table.
        /// </summary>
        public sealed class Call
        {
            /// <summary>The node tag identifying the kind of call.</summary>
            public CallKind Kind { get; }

            /// <summary>The call ID within the format.</summary>
            public ulong Id { get; }

            /// <summary>Byte offset of the call node in the uncompressed FXR.</summary>
            public long NodeOffset { get; }

            /// <summary>The container's secondary count, whose meaning is unresolved.</summary>
            public int SecondaryParameterCount { get; }

            /// <summary>The parameters in their original order, indexed from zero.</summary>
            public IReadOnlyList<Parameter> Parameters { get; }

            internal Call(CallKind kind, ulong id, long nodeOffset, int secondaryParameterCount,
                IReadOnlyList<Parameter> parameters)
            {
                Kind = kind;
                Id = id;
                NodeOffset = nodeOffset;
                SecondaryParameterCount = secondaryParameterCount;
                Parameters = parameters;
            }
        }

        /// <summary>
        /// One entry in a call's parameter list. Unsupported types retain their tag and node offset.
        /// </summary>
        public sealed class Parameter
        {
            /// <summary>FXR2 node tag of the parameter.</summary>
            public uint NodeType { get; }

            /// <summary>Byte offset of the parameter node in the uncompressed FXR.</summary>
            public long NodeOffset { get; }

            /// <summary>Byte offset of the scalar or vector data, when decoded.</summary>
            public long? ValueOffset { get; }

            /// <summary>The observed role, when identified for this call and index.</summary>
            public ParameterRole Role { get; }

            /// <summary>Type-1 integer value, when present.</summary>
            public int? Int32Value { get; }

            /// <summary>Type-7 floating-point value, when present.</summary>
            public float? Float32Value { get; }

            /// <summary>Type-19 vector key values in stored order.</summary>
            public IReadOnlyList<Vector4> Vector4Values { get; }

            internal Parameter(uint nodeType, long nodeOffset, ParameterRole role, long? valueOffset = null,
                int? int32Value = null, float? float32Value = null, IReadOnlyList<Vector4> vector4Values = null)
            {
                NodeType = nodeType;
                NodeOffset = nodeOffset;
                Role = role;
                ValueOffset = valueOffset;
                Int32Value = int32Value;
                Float32Value = float32Value;
                Vector4Values = vector4Values ?? Array.Empty<Vector4>();
            }
        }
    }
}
