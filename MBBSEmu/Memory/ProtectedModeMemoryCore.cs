using Iced.Intel;
using MBBSEmu.Disassembler.Artifacts;
using MBBSEmu.Logging;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Decoder = Iced.Intel.Decoder;

namespace MBBSEmu.Memory
{
    /// <summary>
    ///     Handles Memory Operations for the Module
    ///
    ///     Information of x86 Memory Segmentation: https://en.wikipedia.org/wiki/X86_memory_segmentation
    /// </summary>
    public unsafe class ProtectedModeMemoryCore : AbstractMemoryCore, IMemoryCore
    {
        private readonly byte[][] _memorySegments = new byte[0x10000][];
        private readonly int[] _segmentLengths = new int[0x10000];
        private readonly nint[] _segmentPointerTable = GC.AllocateArray<nint>(0x10000, pinned: true);
        private readonly byte** _segmentPointers;
        private readonly Segment[] _segments = new Segment[0x10000];
        private readonly Instruction[][] _decompiledSegments = new Instruction[0x10000][];

        private sealed class SegmentCodeReader : CodeReader
        {
            private byte[] _segment;
            private int _position;
            private int _end;

            public void Reset(byte[] segment, int position, int end)
            {
                _segment = segment;
                _position = position;
                _end = end;
            }

            public override int ReadByte() => _position < _end ? _segment[_position++] : -1;
        }

        private readonly SegmentCodeReader _codeReader;
        private readonly Decoder _decoder;

        public override byte** GetSegmentPointerTable() => _segmentPointers;

        private const ushort HEAP_BASE_SEGMENT = 0x1000; //0x1000->0x1FFF == 256MB
        private FarPtr _nextHeapPointer = new FarPtr(HEAP_BASE_SEGMENT, 0);
        private const ushort REALMODE_BASE_SEGMENT = 0x2000; //0x2000->0x2FFF == 256MB
        private FarPtr _currentRealModePointer = new FarPtr(REALMODE_BASE_SEGMENT, 0);
        private readonly PointerDictionary<Dictionary<ushort, FarPtr>> _bigMemoryBlocks = new();
        private readonly Dictionary<ushort, MemoryAllocator> _heapAllocators = new();
        private readonly HashSet<ushort> _realModeSegments = new();

        public ProtectedModeMemoryCore(IMessageLogger logger) : base(logger)
        {
            _segmentPointers = (byte**)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_segmentPointerTable));
            _codeReader = new SegmentCodeReader();
            _decoder = Decoder.Create(16, _codeReader);

            //Add Segment 0 by default, stack segment
            AddSegment(0);
        }

        public override FarPtr Malloc(uint size)
        {
            foreach (var allocator in _heapAllocators.Values)
            {
                if (allocator.RemainingBytes < size)
                    continue;

                var ptr = allocator.Malloc(size);
                if (!ptr.IsNull())
                    return ptr;
            }

            // no segment could allocate, create a new allocator to handle it
            AddSegment(_nextHeapPointer.Segment);

            // I hate null pointers/offsets so start the allocator at offset 2
            var memoryAllocator = new MemoryAllocator(_logger, _nextHeapPointer + 2, 0xFFFE, alignment: 2);
            _heapAllocators.Add(_nextHeapPointer.Segment, memoryAllocator);

            _nextHeapPointer.Segment++;

            var allocatedPointer = memoryAllocator.Malloc(size);

            if (allocatedPointer.IsNull())
                _logger.Warn($"Failed to allocate {size} bytes: a single allocation cannot exceed the {0xFFFE} bytes available in one heap segment.");

            return allocatedPointer;
        }

        public override void Free(FarPtr ptr)
        {
            if (ptr.IsNull())
                return;

            // A real-mode allocation is a whole selector, not a block in the C heap.
            if (ptr.Offset == 0 && _realModeSegments.Contains(ptr.Segment))
            {
                RemoveSegment(ptr.Segment);
                return;
            }

            if (!_heapAllocators.TryGetValue(ptr.Segment, out var memoryAllocator))
            {
                _logger.Error($"Attempted to deallocate memory from an unknown segment {ptr}");
                return;
            }

            memoryAllocator.Free(ptr);
        }

        public int GetAllocatedMemorySize(FarPtr ptr)
        {
            if (!_heapAllocators.TryGetValue(ptr.Segment, out var memoryAllocator))
                return -1;

            return memoryAllocator.GetAllocatedMemorySize(ptr);
        }

        public string ToHexString(FarPtr ptr, int length)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        ///     Deletes all defined Segments from Memory
        /// </summary>
        public override void Clear()
        {
            base.Clear();

            Array.Clear(_memorySegments, 0, _memorySegments.Length);
            Array.Clear(_segmentLengths, 0, _segmentLengths.Length);
            Array.Clear(_segmentPointerTable, 0, _segmentPointerTable.Length);
            Array.Clear(_segments, 0, _segments.Length);
            Array.Clear(_decompiledSegments, 0, _decompiledSegments.Length);

            _nextHeapPointer = new FarPtr(HEAP_BASE_SEGMENT, 0);
            _currentRealModePointer = new FarPtr(REALMODE_BASE_SEGMENT, 0);
            _bigMemoryBlocks.Clear();
            _heapAllocators.Clear();
            _realModeSegments.Clear();
        }

        /// <summary>
        ///     Adds a new Memory Segment containing 65536 bytes
        /// </summary>
        /// <param name="segmentNumber"></param>
        /// <param name="size"></param>
        public void AddSegment(ushort segmentNumber, int size = 0x10000)
        {
            if (_memorySegments[segmentNumber] != null)
                throw new Exception($"Segment with number {segmentNumber} already defined");

            var allocSize = size >= 0x10000 ? size + 16 : size;
            var segmentMemory = GC.AllocateArray<byte>(allocSize, pinned: true);
            _memorySegments[segmentNumber] = segmentMemory;
            _segmentLengths[segmentNumber] = size;
            _segmentPointers[segmentNumber] = size >= 0x10000
                ? (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(segmentMemory))
                : null;
        }

        /// <summary>
        ///     Removes the specified segment and any real-mode allocation ownership.
        /// </summary>
        /// <param name="segment"></param>
        public void RemoveSegment(ushort segment)
        {
            _realModeSegments.Remove(segment);
            _memorySegments[segment] = null;
            _segmentLengths[segment] = 0;
            _segmentPointers[segment] = null;
            _segments[segment] = null;
            _decompiledSegments[segment] = null;
        }

        /// <summary>
        ///     Directly adds a raw segment from an NE file segment
        /// </summary>
        /// <param name="segment"></param>
        public void AddSegment(Segment segment)
        {
            //Get Address for this Segment, reusing existing buffer if already allocated
            var segmentMemory = _memorySegments[segment.Ordinal];
            if (segmentMemory == null || segmentMemory.Length < 0x10010)
            {
                segmentMemory = GC.AllocateArray<byte>(0x10010, pinned: true);
                _memorySegments[segment.Ordinal] = segmentMemory;
            }
            else
            {
                Array.Clear(segmentMemory, 0, segmentMemory.Length);
            }
            _segmentLengths[segment.Ordinal] = 0x10000;

            //Add the data to memory and record the segment offset in memory
            Array.Copy(segment.Data, 0, segmentMemory, 0, segment.Data.Length);
            _segmentPointers[segment.Ordinal] = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(segmentMemory));

            if (segment.Flags.Contains(EnumSegmentFlags.Code))
            {
                //Decode the Segment
                var instructionList = new InstructionList();
                var codeReader = new ByteArrayCodeReader(segment.Data);
                var decoder = Decoder.Create(16, codeReader);
                decoder.IP = 0x0;

                while (decoder.IP < (ulong)segment.Data.Length)
                {
                    decoder.Decode(out instructionList.AllocUninitializedElement());
                }

                _decompiledSegments[segment.Ordinal] = new Instruction[0x10000];
                foreach (var i in instructionList)
                {
                    _decompiledSegments[segment.Ordinal][i.IP16] = i;
                }
            }
            else
            {
                _decompiledSegments[segment.Ordinal] = null;
            }

            _segments[segment.Ordinal] = segment;
        }

        /// <summary>
        ///     Adds a Decompiled code segment
        /// </summary>
        /// <param name="segmentNumber"></param>
        /// <param name="segmentInstructionList"></param>
        public void AddSegment(ushort segmentNumber, InstructionList segmentInstructionList)
        {
            _decompiledSegments[segmentNumber] = new Instruction[0x10000];
            foreach (var i in segmentInstructionList)
            {
                _decompiledSegments[segmentNumber][i.IP16] = i;
            }
        }

        /// <summary>
        ///     Returns the Segment information for the desired Segment Number
        /// </summary>
        /// <param name="segmentNumber"></param>
        /// <returns></returns>
        [MethodImpl(CompilerOptimizations)]
        public Segment GetSegment(ushort segmentNumber) => _segments[segmentNumber];

        /// <summary>
        ///     Verifies the specified segment is defined
        /// </summary>
        /// <param name="segmentNumber"></param>
        /// <returns></returns>
        [MethodImpl(CompilerOptimizations)]
        public bool HasSegment(ushort segmentNumber) => _memorySegments[segmentNumber] != null;

        /// <summary>
        ///     Returns the decompiled instruction from the specified segment:pointer
        /// </summary>
        /// <param name="segment"></param>
        /// <param name="instructionPointer"></param>
        /// <returns></returns>
        [MethodImpl(CompilerOptimizations)]
        public Instruction GetInstruction(ushort segment, ushort instructionPointer)
        {
            if (_memorySegments[segment] != null)
                return Recompile(segment, instructionPointer);

            var seg = _decompiledSegments[segment];
            if (seg != null)
                return seg[instructionPointer];

            return Recompile(segment, instructionPointer);
        }

        [MethodImpl(CompilerOptimizations)]
        public Instruction Recompile(ushort segment, ushort instructionPointer)
        {
            //Decode directly from the live bytes at segment:instructionPointer (up to 15 bytes,
            //bounded by the remaining segment data) so modified code bytes are never stale
            var segLen = _segmentLengths[segment];
            var remaining = segLen > 0 ? segLen - instructionPointer : 15;
            var bytesToRead = (ushort)Math.Clamp(remaining, 0, 15);
            _ = VirtualToPhysical(segment, instructionPointer).Slice(0, bytesToRead);

            _codeReader.Reset(_memorySegments[segment], instructionPointer, instructionPointer + bytesToRead);
            _decoder.IP = instructionPointer;
            _decoder.Decode(out var outputInstruction);

            if (_decompiledSegments[segment] != null)
                _decompiledSegments[segment][instructionPointer] = outputInstruction;

            return outputInstruction;
        }

        [MethodImpl(CompilerOptimizations)]
        public override unsafe byte* GetSegmentPointer(ushort segmentNumber) => _segmentPointers[segmentNumber];

        [MethodImpl(CompilerOptimizations)]
        public override Span<byte> VirtualToPhysical(ushort segment, ushort offset) =>
            _memorySegments[segment].AsSpan(0, _segmentLengths[segment]).Slice(offset);

        /// <summary>
        ///     Allocates the specific number of Big Memory Blocks with the desired size
        /// </summary>
        /// <param name="quantity"></param>
        /// <param name="size"></param>
        /// <returns></returns>
        public override FarPtr AllocateBigMemoryBlock(ushort quantity, ushort size)
        {
            var newBlockOffset = _bigMemoryBlocks.Allocate(new Dictionary<ushort, FarPtr>());

            //Fill the Region
            for (ushort i = 0; i < quantity; i++)
                _bigMemoryBlocks[newBlockOffset].Add(i, AllocateVariable($"ALCBLOK-{newBlockOffset}-{i}", size));

            return new FarPtr(0xFFFF, (ushort)newBlockOffset);
        }

        /// <summary>
        ///     Returns the specified block by index in the desired memory block
        /// </summary>
        /// <param name="block"></param>
        /// <param name="index"></param>
        /// <returns></returns>
        public override FarPtr GetBigMemoryBlock(FarPtr block, ushort index) => _bigMemoryBlocks[block.Offset][index];

        /// <summary>
        ///     Returns a newly allocated Segment in "Real Mode" memory
        /// </summary>
        /// <returns></returns>
        public override FarPtr AllocateRealModeSegment(ushort segmentSize = ushort.MaxValue)
        {
            _currentRealModePointer.Segment++;
            var realModeSegment = new FarPtr(_currentRealModePointer);
            AddSegment(realModeSegment.Segment, segmentSize);
            _realModeSegments.Add(realModeSegment.Segment);
            return realModeSegment;
        }

        public ReadOnlySpan<byte> GetMemorySegment(ushort segment) =>
            _memorySegments[segment].AsSpan(0, _segmentLengths[segment]);
    }
}
