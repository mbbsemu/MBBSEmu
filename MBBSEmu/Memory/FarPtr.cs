using System;
using System.Globalization;

namespace MBBSEmu.Memory
{
    /// <summary>
    ///     Represents a far Int16:Int16 Pointer, containing segment + offset.
    /// </summary>
    public class FarPtr : IEquatable<FarPtr>
    {
        public ushort Segment { get; set; }
        public ushort Offset { get; set; }

        /// <summary>
        ///     True when this pointer holds a 32-bit flat address (high word/low word) rather than a 16-bit
        ///     segment:offset. Integer arithmetic on a flat pointer carries into the high word instead of
        ///     wrapping within the 64KB segment.
        /// </summary>
        public bool IsFlat { get; init; }

        public byte[] Data
        {
            get => BitConverter.GetBytes((Segment << 16) | Offset);
            set
            {
                Offset = BitConverter.ToUInt16(value, 0);
                Segment = BitConverter.ToUInt16(value, 2);
            }
        }

        public const ushort Size = 4;

        public FarPtr() { }

        public FarPtr(ReadOnlySpan<byte> farPtrSpan)
        {
            FromSpan(farPtrSpan);
        }

        public FarPtr(ReadOnlySpan<byte> farPtrSpan, int startIndex)
        {
            FromSpan(farPtrSpan.Slice(startIndex, 4));
        }

        public FarPtr(ushort segment, ushort offset)
        {
            Segment = segment;
            Offset = offset;
        }

        public FarPtr(FarPtr pointer)
        {
            Segment = pointer.Segment;
            Offset = pointer.Offset;
            IsFlat = pointer.IsFlat;
        }

        public FarPtr(string pointer)
        {
            var splitPointer = pointer.Split(':');

            if (splitPointer.Length != 2
                || !ushort.TryParse(splitPointer[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsedSegment)
                || !ushort.TryParse(splitPointer[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsedOffset))
                throw new ArgumentException($"Invalid Pointer String: {pointer}");

            Segment = parsedSegment;
            Offset = parsedOffset;
        }

        public void FromSpan(ReadOnlySpan<byte> farPtrSpan)
        {
            Data = farPtrSpan.ToArray();
        }

        public bool IsNull() => FarPtr.Empty.Equals(this);

        /// <summary>
        ///     Returns the int16:int16 pointer as a 32-bit value
        /// </summary>
        /// <returns></returns>
        public uint ToUInt32() => (uint)((Segment << 16) | Offset);

        /// <summary>
        ///     Constructs a FarPtr from a 32-bit flat address (high 16 bits = Segment, low 16 bits = Offset)
        /// </summary>
        public static FarPtr FromUInt32(uint address) =>
            new FarPtr((ushort)(address >> 16), (ushort)(address & 0xFFFF)) { IsFlat = true };

        public bool IsAligned(ushort alignment) => (Offset & (alignment - 1)) == 0;

        /// <summary>
        ///     Returns the int16:int16 pointer as a string
        /// </summary>
        /// <returns></returns>
        public override string ToString() => $"{Segment:X4}:{Offset:X4}";

        public bool Equals(FarPtr other)
        {
            if (other == null)
                return false;

            return (Segment == other.Segment && Offset == other.Offset);
        }

        public override bool Equals(object obj) => Equals(obj as FarPtr);

        public override int GetHashCode() => (int)ToUInt32();

        public static bool operator ==(FarPtr left, FarPtr right)
        {
            if (left is null && right is null)
                return true;

            if (left is null || right is null)
                return false;

            return left.Equals(right);
        }

        public static bool operator !=(FarPtr left, FarPtr right)
        {
            if (left is null && right is null)
                return false;

            if (left is null || right is null)
                return true;

            return !left.Equals(right);
        }

        public static FarPtr Empty => new FarPtr(0, 0);
        public static FarPtr Null => Empty;

        public static FarPtr operator +(FarPtr i, FarPtr j)
        {
            int segment = i.Segment + j.Segment;
            int offset = i.Offset + j.Offset;
            if (offset >= 0x10000)
                ++segment;

#if DEBUG
            if (segment > 0xFFFF)
                throw new ArgumentException("Segment addition overflowed");
#endif
            return new FarPtr((ushort)segment, (ushort)(offset & 0xFFFF)) { IsFlat = i.IsFlat || j.IsFlat };
        }

        /// <summary>
        ///     Adds a signed byte delta: wraps within the segment for 16-bit pointers, carries into the
        ///     high word for 32-bit flat pointers
        /// </summary>
        private static FarPtr AddDelta(FarPtr i, int v) => i.IsFlat
            ? FromUInt32((uint)(i.ToUInt32() + v))
            : new FarPtr(i.Segment, (ushort)(i.Offset + v));

        public static FarPtr operator +(FarPtr i, ushort v) => AddDelta(i, v);
        public static FarPtr operator +(FarPtr i, int v) => AddDelta(i, v);
        public static FarPtr operator -(FarPtr i, ushort v) => AddDelta(i, -v);
        public static FarPtr operator -(FarPtr i, int v) => AddDelta(i, -v);

        public static FarPtr operator ++(FarPtr i) => AddDelta(i, 1);
        public static FarPtr operator --(FarPtr i) => AddDelta(i, -1);

        public static bool operator >(FarPtr l, FarPtr r) => l.ToUInt32() > r.ToUInt32();
        public static bool operator >=(FarPtr l, FarPtr r) => l.ToUInt32() >= r.ToUInt32();

        public static bool operator <(FarPtr l, FarPtr r) => l.ToUInt32() < r.ToUInt32();
        public static bool operator <=(FarPtr l, FarPtr r) => l.ToUInt32() <= r.ToUInt32();
    }
}
