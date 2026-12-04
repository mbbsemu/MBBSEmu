using Iced.Intel;
using MBBSEmu.Disassembler;
using MBBSEmu.Logging;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Decoder = Iced.Intel.Decoder;

namespace MBBSEmu.Memory
{
    /// <summary>
    ///     32-bit flat virtual address space (4GB, lazily allocated in 64KB pages) for Win32 PE32 modules.
    ///
    ///     Virtual address layout:
    ///       0x00000000 - 0x0000FFFF : Unmapped null-pointer guard page
    ///       0x00010000 - 0x0001FFFF : TEB / TIB (FS segment base)
    ///       0x00100000 - 0x002FFFFF : 2MB Thread Stack (lazily committed)
    ///       0x10000000 - 0x1FFFFFFF : Loaded PE32 DLL images
    ///       0x20000000 - 0x6FFFFFFF : 32-bit Heap &amp; Host Variables
    ///       0xFE000000 - 0xFEFFFFFF : Import Thunk / Exported Function Virtual Addresses
    ///       0xFFFF0000 - 0xFFFFFFFF : Execution Halt Sentinel (0xFFFFFFFF)
    ///
    ///     Interoperates seamlessly with FarPtr via ((uint)Segment &lt;&lt; 16) | Offset.
    /// </summary>
    public unsafe class Flat32MemoryCore : AbstractMemoryCore, IMemoryCore
    {
        public const uint TEB_BASE = 0x00010000;
        public const uint STACK_LIMIT = 0x00100000;
        public const uint STACK_TOP = 0x002FFFF0;
        public const uint STACK_END = 0x00300000;
        public const uint IMAGE_DEFAULT_BASE = 0x10000000;
        public const uint HEAP_BASE = 0x20000000;
        public const uint HEAP_END = 0x70000000;
        public const uint THUNK_BASE = 0xFE000000;
        public const uint THUNK_END = 0xFF000000;
        public const uint HALT_SENTINEL = 0xFFFFFFFF;

        private const int PAGE_SIZE = 0x10000; // 64KB pages matching FarPtr high/low 16-bit split
        private const int PAGE_MASK = PAGE_SIZE - 1;

        private readonly byte[][] _pages = new byte[0x10000][];
        private readonly nint[] _pagePointerTable = GC.AllocateArray<nint>(0x10000, pinned: true);
        private readonly byte** _pagePointers;

        private uint _nextHeapAddress = HEAP_BASE + 8;
        private uint _nextImageAddress = IMAGE_DEFAULT_BASE;
        private uint _nextThunkAddress = THUNK_BASE + 0x10;
        private readonly Dictionary<uint, int> _allocatedSizes = new();
        private readonly PointerDictionary<Dictionary<ushort, FarPtr>> _bigMemoryBlocks = new();

        private sealed class Flat32CodeReader : CodeReader
        {
            private readonly Flat32MemoryCore _memory;
            private uint _address;
            private int _remaining;

            public Flat32CodeReader(Flat32MemoryCore memory) => _memory = memory;

            public void Reset(uint address, int maxBytes)
            {
                _address = address;
                _remaining = maxBytes;
            }

            public override int ReadByte()
            {
                if (_remaining <= 0)
                    return -1;

                var page = _memory._pages[_address >> 16];
                if (page == null)
                    return -1;

                _remaining--;
                var b = page[_address & PAGE_MASK];
                _address++;
                return b;
            }
        }

        private readonly Flat32CodeReader _codeReader;
        private readonly Decoder _decoder;

        public Flat32MemoryCore(IMessageLogger logger) : base(logger)
        {
            _pagePointers = (byte**)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_pagePointerTable));
            _codeReader = new Flat32CodeReader(this);
            _decoder = Decoder.Create(32, _codeReader);

            InitializeTeb();
        }

        private void InitializeTeb()
        {
            EnsurePage(TEB_BASE >> 16);
            SetDWord32(TEB_BASE + 0x00, 0xFFFFFFFF); // NT_TIB.ExceptionList = END_OF_CHAIN
            SetDWord32(TEB_BASE + 0x04, STACK_TOP);  // NT_TIB.StackBase
            SetDWord32(TEB_BASE + 0x08, STACK_LIMIT); // NT_TIB.StackLimit
            SetDWord32(TEB_BASE + 0x18, TEB_BASE);   // NT_TIB.Self
            SetDWord32(TEB_BASE + 0x20, 0x00001000); // ClientId.UniqueProcess
            SetDWord32(TEB_BASE + 0x24, 0x00001001); // ClientId.UniqueThread
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsurePage(uint pageIndex)
        {
            if (_pages[pageIndex] != null)
                return;

            var page = GC.AllocateArray<byte>(PAGE_SIZE, pinned: true);
            _pages[pageIndex] = page;
            _pagePointers[pageIndex] = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(page));
        }

        public void EnsureRange(uint address, uint size)
        {
            if (size == 0)
                return;

            var startPage = address >> 16;
            var endPage = (uint)(((ulong)address + size - 1) >> 16);
            for (var p = startPage; p <= endPage; p++)
                EnsurePage(p);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool HasPage(ushort pageIndex) => _pages[pageIndex] != null;

        /// <summary>
        ///     Allocates a unique virtual address in the import thunk region (0xFE000000..0xFEFFFFFF).
        /// </summary>
        public uint AllocateThunk()
        {
            var addr = _nextThunkAddress;
            _nextThunkAddress += 4;
            if (_nextThunkAddress >= THUNK_END)
                throw new OutOfMemoryException("32-bit virtual thunk address space exhausted");
            return addr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private byte[] GetPageForAccess(uint address)
        {
            var pageIndex = address >> 16;
            var page = _pages[pageIndex];
            if (page != null)
                return page;

            // Lazily commit stack pages on demand
            if (address >= STACK_LIMIT && address < STACK_END)
            {
                EnsurePage(pageIndex);
                return _pages[pageIndex];
            }

            throw new AccessViolationException($"Unmapped 32-bit memory access at 0x{address:X8}");
        }

        /// <summary>
        ///     Maps a PE32 image into flat 32-bit memory (headers + all sections) and applies base relocations if relocated.
        ///     Returns the actual base address where the image was loaded.
        /// </summary>
        public uint MapPEImage(PEFile peFile)
        {
            var loadBase = peFile.ImageBase;
            var alignedSize = (peFile.SizeOfImage + 0xFFFFu) & ~0xFFFFu;

            // Check if preferred base collides with already-mapped pages
            var collision = loadBase == 0;
            if (!collision)
            {
                var startPage = loadBase >> 16;
                var endPage = (uint)(((ulong)loadBase + alignedSize - 1) >> 16);
                for (var p = startPage; p <= endPage; p++)
                {
                    if (_pages[p] != null)
                    {
                        collision = true;
                        break;
                    }
                }
            }

            if (collision)
            {
                while (true)
                {
                    var candidate = _nextImageAddress;
                    var startPage = candidate >> 16;
                    var endPage = (uint)(((ulong)candidate + alignedSize - 1) >> 16);
                    var free = true;
                    for (var p = startPage; p <= endPage; p++)
                    {
                        if (_pages[p] != null)
                        {
                            free = false;
                            break;
                        }
                    }

                    if (free)
                    {
                        loadBase = candidate;
                        break;
                    }

                    _nextImageAddress += 0x10000;
                }
            }

            _nextImageAddress = Math.Max(_nextImageAddress, loadBase + alignedSize);
            peFile.LoadedImageBase = loadBase;

            // Allocate and zero the entire virtual image
            EnsureRange(loadBase, peFile.SizeOfImage);
            FillBytes32(loadBase, (int)peFile.SizeOfImage, 0);

            // Copy PE headers (MSVC CRT validates MZ/PE headers at ImageBase during DllMain)
            var headerBytes = (int)Math.Min(peFile.SizeOfHeaders, (uint)peFile.FileContent.Length);
            if (headerBytes > 0)
                SetBytes32(loadBase, peFile.FileContent.AsSpan(0, headerBytes));

            // Map each section
            foreach (var sec in peFile.Sections)
            {
                if (sec.RawData.Length > 0)
                    SetBytes32(loadBase + sec.VirtualAddress, sec.RawData);
            }

            // Apply base relocations if loaded at a different address than preferred ImageBase
            var delta = loadBase - peFile.ImageBase;
            if (delta != 0)
            {
                foreach (var reloc in peFile.BaseRelocations)
                {
                    if (reloc.Type == PEFile.IMAGE_REL_BASED_HIGHLOW)
                    {
                        var targetAddr = loadBase + reloc.Rva;
                        var current = GetDWord32(targetAddr);
                        SetDWord32(targetAddr, current + delta);
                    }
                }
            }

            return loadBase;
        }

        // *** Flat 32-bit Read / Write Operations ***

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte GetByte32(uint address) => GetPageForAccess(address)[address & PAGE_MASK];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetByte32(uint address, byte value) => GetPageForAccess(address)[address & PAGE_MASK] = value;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ushort GetWord32(uint address)
        {
            var off = (int)(address & PAGE_MASK);
            if (off <= PAGE_SIZE - 2)
            {
                var page = GetPageForAccess(address);
                return Unsafe.ReadUnaligned<ushort>(ref page[off]);
            }

            return (ushort)(GetByte32(address) | (GetByte32(address + 1) << 8));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetWord32(uint address, ushort value)
        {
            var off = (int)(address & PAGE_MASK);
            if (off <= PAGE_SIZE - 2)
            {
                var page = GetPageForAccess(address);
                Unsafe.WriteUnaligned(ref page[off], value);
                return;
            }

            SetByte32(address, (byte)value);
            SetByte32(address + 1, (byte)(value >> 8));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint GetDWord32(uint address)
        {
            var off = (int)(address & PAGE_MASK);
            if (off <= PAGE_SIZE - 4)
            {
                var page = GetPageForAccess(address);
                return Unsafe.ReadUnaligned<uint>(ref page[off]);
            }

            return (uint)(GetByte32(address)
                | (GetByte32(address + 1) << 8)
                | (GetByte32(address + 2) << 16)
                | (GetByte32(address + 3) << 24));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetDWord32(uint address, uint value)
        {
            var off = (int)(address & PAGE_MASK);
            if (off <= PAGE_SIZE - 4)
            {
                var page = GetPageForAccess(address);
                Unsafe.WriteUnaligned(ref page[off], value);
                return;
            }

            SetByte32(address, (byte)value);
            SetByte32(address + 1, (byte)(value >> 8));
            SetByte32(address + 2, (byte)(value >> 16));
            SetByte32(address + 3, (byte)(value >> 24));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ulong GetQWord32(uint address)
        {
            var off = (int)(address & PAGE_MASK);
            if (off <= PAGE_SIZE - 8)
            {
                var page = GetPageForAccess(address);
                return Unsafe.ReadUnaligned<ulong>(ref page[off]);
            }

            return GetDWord32(address) | ((ulong)GetDWord32(address + 4) << 32);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetQWord32(uint address, ulong value)
        {
            var off = (int)(address & PAGE_MASK);
            if (off <= PAGE_SIZE - 8)
            {
                var page = GetPageForAccess(address);
                Unsafe.WriteUnaligned(ref page[off], value);
                return;
            }

            SetDWord32(address, (uint)value);
            SetDWord32(address + 4, (uint)(value >> 32));
        }

        public ReadOnlySpan<byte> GetBytes32(uint address, int count)
        {
            if (count == 0)
                return ReadOnlySpan<byte>.Empty;

            var off = (int)(address & PAGE_MASK);
            if (off + count <= PAGE_SIZE)
                return GetPageForAccess(address).AsSpan(off, count);

            var buffer = new byte[count];
            var written = 0;
            var cur = address;
            while (written < count)
            {
                var page = GetPageForAccess(cur);
                var pageOff = (int)(cur & PAGE_MASK);
                var chunk = Math.Min(count - written, PAGE_SIZE - pageOff);
                Buffer.BlockCopy(page, pageOff, buffer, written, chunk);
                written += chunk;
                cur += (uint)chunk;
            }

            return buffer;
        }

        public void SetBytes32(uint address, ReadOnlySpan<byte> data)
        {
            var read = 0;
            var cur = address;
            while (read < data.Length)
            {
                var page = GetPageForAccess(cur);
                var pageOff = (int)(cur & PAGE_MASK);
                var chunk = Math.Min(data.Length - read, PAGE_SIZE - pageOff);
                data.Slice(read, chunk).CopyTo(page.AsSpan(pageOff, chunk));
                read += chunk;
                cur += (uint)chunk;
            }
        }

        public void FillBytes32(uint address, int count, byte value)
        {
            var written = 0;
            var cur = address;
            while (written < count)
            {
                var page = GetPageForAccess(cur);
                var pageOff = (int)(cur & PAGE_MASK);
                var chunk = Math.Min(count - written, PAGE_SIZE - pageOff);
                page.AsSpan(pageOff, chunk).Fill(value);
                written += chunk;
                cur += (uint)chunk;
            }
        }

        public ReadOnlySpan<byte> GetString32(uint address, bool stripNull = false)
        {
            var off = (int)(address & PAGE_MASK);
            var firstPage = GetPageForAccess(address);
            var span = firstPage.AsSpan(off);
            var nullIdx = span.IndexOf((byte)0);
            if (nullIdx >= 0)
                return span.Slice(0, nullIdx + (stripNull ? 0 : 1));

            // String crosses a 64KB page boundary
            var result = new List<byte>(span.Length + 64);
            result.AddRange(span.ToArray());
            var cur = (address & ~0xFFFFu) + PAGE_SIZE;
            while (true)
            {
                var page = GetPageForAccess(cur);
                var idx = Array.IndexOf(page, (byte)0);
                if (idx >= 0)
                {
                    var take = idx + (stripNull ? 0 : 1);
                    for (var i = 0; i < take; i++)
                        result.Add(page[i]);
                    return result.ToArray();
                }

                result.AddRange(page);
                cur += PAGE_SIZE;
            }
        }

        public Instruction GetInstruction32(uint eip)
        {
            _codeReader.Reset(eip, 15);
            _decoder.IP = eip;
            _decoder.Decode(out var instruction);
            return instruction;
        }

        // *** IMemoryCore Implementation (bridging segment:offset to flat 32-bit address) ***

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint ToFlat(ushort segment, ushort offset) => ((uint)segment << 16) | offset;

        public override byte GetByte(ushort segment, ushort offset) => GetByte32(ToFlat(segment, offset));
        public override ushort GetWord(ushort segment, ushort offset) => GetWord32(ToFlat(segment, offset));
        public override uint GetDWord(ushort segment, ushort offset) => GetDWord32(ToFlat(segment, offset));
        public override ReadOnlySpan<byte> GetArray(ushort segment, ushort offset, ushort count) => GetBytes32(ToFlat(segment, offset), count);
        public override ReadOnlySpan<byte> GetString(ushort segment, ushort offset, bool stripNull = false) => GetString32(ToFlat(segment, offset), stripNull);

        public override void SetByte(ushort segment, ushort offset, byte value) => SetByte32(ToFlat(segment, offset), value);
        public override void SetWord(ushort segment, ushort offset, ushort value) => SetWord32(ToFlat(segment, offset), value);
        public override void SetDWord(ushort segment, ushort offset, uint value) => SetDWord32(ToFlat(segment, offset), value);
        public override void SetArray(ushort segment, ushort offset, ReadOnlySpan<byte> array) => SetBytes32(ToFlat(segment, offset), array);
        public override void FillArray(ushort segment, ushort offset, int count, byte value) => FillBytes32(ToFlat(segment, offset), count, value);

        public override Span<byte> VirtualToPhysical(ushort segment, ushort offset)
        {
            var addr = ToFlat(segment, offset);
            return GetPageForAccess(addr).AsSpan(offset);
        }

        public Instruction GetInstruction(ushort segment, ushort instructionPointer) =>
            GetInstruction32(ToFlat(segment, instructionPointer));

        public Instruction Recompile(ushort segment, ushort instructionPointer) =>
            GetInstruction32(ToFlat(segment, instructionPointer));

        public override FarPtr Malloc(uint size)
        {
            if (size == 0)
                size = 4;

            // Align to 8 bytes
            var alignedSize = (size + 7u) & ~7u;

            // Keep allocations <= 0xFF00 within a single 64KB page so FarPtr offset math never wraps
            if (alignedSize <= 0xFF00)
            {
                var pageOff = _nextHeapAddress & PAGE_MASK;
                if (pageOff + alignedSize > PAGE_SIZE)
                    _nextHeapAddress = (_nextHeapAddress & ~0xFFFFu) + PAGE_SIZE + 8;
            }

            if ((ulong)_nextHeapAddress + alignedSize > HEAP_END)
            {
                _logger.Warn($"Failed to allocate {size} bytes in 32-bit flat heap");
                return FarPtr.Empty;
            }

            var addr = _nextHeapAddress;
            _nextHeapAddress += alignedSize;
            EnsureRange(addr, alignedSize);
            _allocatedSizes[addr] = (int)size;
            return FarPtr.FromUInt32(addr);
        }

        public override void Free(FarPtr ptr)
        {
            if (ptr == null || ptr.IsNull())
                return;

            _allocatedSizes.Remove(ptr.ToUInt32());
        }

        public int GetAllocatedMemorySize(FarPtr ptr)
        {
            if (ptr == null || ptr.IsNull())
                return -1;

            return _allocatedSizes.TryGetValue(ptr.ToUInt32(), out var size) ? size : -1;
        }

        public override void Clear()
        {
            base.Clear();
            Array.Clear(_pages, 0, _pages.Length);
            Array.Clear(_pagePointerTable, 0, _pagePointerTable.Length);
            _nextHeapAddress = HEAP_BASE + 8;
            _nextImageAddress = IMAGE_DEFAULT_BASE;
            _nextThunkAddress = THUNK_BASE + 0x10;
            _allocatedSizes.Clear();
            _bigMemoryBlocks.Clear();
            InitializeTeb();
        }

        public override FarPtr AllocateBigMemoryBlock(ushort quantity, ushort size)
        {
            var newBlockOffset = _bigMemoryBlocks.Allocate(new Dictionary<ushort, FarPtr>());
            for (ushort i = 0; i < quantity; i++)
                _bigMemoryBlocks[newBlockOffset].Add(i, AllocateVariable($"ALCBLOK-{newBlockOffset}-{i}", size));

            return new FarPtr(0xFFFF, (ushort)newBlockOffset);
        }

        public override FarPtr GetBigMemoryBlock(FarPtr block, ushort index) => _bigMemoryBlocks[block.Offset][index];

        public override FarPtr AllocateRealModeSegment(ushort segmentSize = ushort.MaxValue) => Malloc(segmentSize);

        public ReadOnlySpan<byte> GetMemorySegment(ushort segment)
        {
            var page = _pages[segment];
            return page != null ? page.AsSpan() : ReadOnlySpan<byte>.Empty;
        }

        public override byte* GetSegmentPointer(ushort segment) => _pagePointers[segment];
        public override byte** GetSegmentPointerTable() => _pagePointers;
    }
}
