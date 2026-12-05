using Iced.Intel;
using MBBSEmu.Disassembler;
using MBBSEmu.Logging;
using System;
using System.Collections.Generic;
using System.IO;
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
        public const uint PROCESS_ID = 0x00001000;
        public const uint THREAD_ID = 0x00001004;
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

        /// <summary>
        ///     Heap blocks: every allocation is rounded up to a size class; freed blocks go on that class's free list
        ///     and are handed out (zeroed) again before the bump pointer grows the heap
        /// </summary>
        private readonly Dictionary<uint, uint> _blockClassSizes = new();
        private readonly Dictionary<uint, Stack<uint>> _freeBlocks = new();

        /// <summary>
        ///     Heap blocks the host allocated for its own variables; a module's free/realloc must not release them
        /// </summary>
        private readonly HashSet<uint> _hostOwnedBlocks = new();

        protected override void OnHostVariableAllocated(FarPtr pointer) => _hostOwnedBlocks.Add(pointer.ToUInt32());

        /// <summary>
        ///     64KB pages occupied by mapped PE images, which the heap's bump pointer must skip
        /// </summary>
        private readonly bool[] _imagePages = new bool[0x10000];
        private readonly PointerDictionary<Dictionary<ushort, FarPtr>> _bigMemoryBlocks = new();

        private sealed class Flat32CodeReader : CodeReader
        {
            private readonly Flat32MemoryCore _memory;
            private uint _address;
            private int _remaining;

            public Flat32CodeReader(Flat32MemoryCore memory) => _memory = memory;

            /// <summary>
            ///     Set when the last decode needed a byte from an unmapped page
            /// </summary>
            public bool HitUnmappedMemory { get; private set; }

            public void Reset(uint address, int maxBytes)
            {
                HitUnmappedMemory = false;
                _address = address;
                _remaining = maxBytes;
            }

            public override int ReadByte()
            {
                if (_remaining <= 0)
                    return -1;

                var page = _memory._pages[_address >> 16];
                if (page == null)
                {
                    HitUnmappedMemory = true;
                    return -1;
                }

                _remaining--;
                var b = page[_address & PAGE_MASK];
                _address++;
                return b;
            }
        }

        private readonly Flat32CodeReader _codeReader;
        private readonly Decoder _decoder;

        /// <summary>
        ///     Decoded instruction cache: [64KB page][4KB code subpage][offset within subpage].
        ///
        ///     A subpage's array exists only once an instruction has been decoded from it (or an instruction
        ///     decoded from the previous subpage runs into it), so a non-null subpage marks "contains code".
        ///     Entries with Length == 0 are empty. Any write to a code subpage drops that subpage's cache,
        ///     plus entries in the previous subpage whose bytes could run into it.
        /// </summary>
        private const int CODE_SUBPAGE_SHIFT = 12;
        private const int CODE_SUBPAGE_SIZE = 1 << CODE_SUBPAGE_SHIFT;
        private const int CODE_SUBPAGE_MASK = CODE_SUBPAGE_SIZE - 1;
        private const int CODE_SUBPAGES_PER_PAGE = PAGE_SIZE / CODE_SUBPAGE_SIZE;
        private const int MAX_INSTRUCTION_LENGTH = 15;
        private readonly Instruction[][][] _decodeCache = new Instruction[0x10000][][];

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
            SetDWord32(TEB_BASE + 0x20, PROCESS_ID); // ClientId.UniqueProcess
            SetDWord32(TEB_BASE + 0x24, THREAD_ID);  // ClientId.UniqueThread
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

            if ((ulong)address + size > 0x1_0000_0000UL)
                throw new ArgumentOutOfRangeException(nameof(size),
                    $"32-bit range [0x{address:X8}, +0x{size:X8}) wraps past 4GB");

            var startPage = address >> 16;
            var endPage = (uint)(((ulong)address + size - 1) >> 16);
            for (var p = startPage; p <= endPage; p++)
                EnsurePage(p);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool HasPage(ushort pageIndex) => _pages[pageIndex] != null;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsPageAccessible(ushort pageIndex) =>
            _pages[pageIndex] != null || (pageIndex >= (STACK_LIMIT >> 16) && pageIndex < (STACK_END >> 16));

        /// <summary>
        ///     True when every byte of [address, address + length) can be accessed without faulting (mapped, or in the
        ///     lazily committed stack range)
        /// </summary>
        public bool IsRangeAccessible(uint address, uint length)
        {
            if (length == 0)
                return true;
            var last = address + length - 1;
            if (last < address)
                return false;

            for (var page = address >> 16; ; page++)
            {
                if (_pages[page] == null)
                {
                    var pageStart = page << 16;
                    var pageEnd = pageStart + PAGE_MASK;
                    var from = Math.Max(pageStart, address);
                    var to = Math.Min(pageEnd, last);
                    if (from < STACK_LIMIT || to >= STACK_END)
                        return false;
                }

                if (page == last >> 16)
                    return true;
            }
        }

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
        ///     A 64KB page an image can't be mapped to: already in use, or reserved even before it's touched (the null
        ///     page, TEB and lazily committed stack below STACK_END, and the thunk region / halt sentinel at the top)
        /// </summary>
        private bool IsPageUnavailableForImage(uint page) =>
            _pages[page] != null || page < (STACK_END >> 16) || page >= (THUNK_BASE >> 16);

        /// <summary>
        ///     Maps a PE32 image into flat 32-bit memory (headers + all sections) and applies base relocations if relocated.
        ///     Returns the actual base address where the image was loaded.
        /// </summary>
        public uint MapPEImage(PEFile peFile)
        {
            if (peFile.SizeOfImage == 0)
                throw new InvalidDataException($"PE32 image {peFile.FileName} has SizeOfImage == 0");

            var alignedSize = ((ulong)peFile.SizeOfImage + PAGE_MASK) & ~(ulong)PAGE_MASK;
            if (peFile.SizeOfImage > int.MaxValue || alignedSize > THUNK_BASE - STACK_END)
                throw new OutOfMemoryException(
                    $"PE32 image {peFile.FileName} SizeOfImage 0x{peFile.SizeOfImage:X8} exceeds mappable 32-bit range");

            var loadBase = peFile.ImageBase;

            // Check if preferred base is aligned, fits below THUNK_BASE, and doesn't collide with mapped/reserved pages
            var collision = loadBase == 0 || (loadBase & PAGE_MASK) != 0 || (ulong)loadBase + alignedSize > THUNK_BASE;
            if (!collision)
            {
                var startPage = loadBase >> 16;
                var endPage = (uint)(((ulong)loadBase + alignedSize - 1) >> 16);
                for (var p = startPage; p <= endPage; p++)
                {
                    if (IsPageUnavailableForImage(p))
                    {
                        collision = true;
                        break;
                    }
                }
            }

            if (collision)
            {
                var candidate = _nextImageAddress;
                while (true)
                {
                    if ((ulong)candidate + alignedSize > THUNK_BASE)
                        throw new OutOfMemoryException(
                            $"No free range of 0x{alignedSize:X} bytes below 0x{THUNK_BASE:X8} to map PE32 image {peFile.FileName}");
                    var startPage = candidate >> 16;
                    var endPage = (uint)(((ulong)candidate + alignedSize - 1) >> 16);
                    var free = true;
                    for (var p = startPage; p <= endPage; p++)
                    {
                        if (IsPageUnavailableForImage(p))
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

                    candidate += PAGE_SIZE;
                }
            }

            // Validate section and relocation bounds before mutating memory or image tracking state
            foreach (var sec in peFile.Sections)
            {
                var maxRaw = sec.VirtualSize != 0 ? Math.Min((uint)sec.RawData.Length, sec.VirtualSize) : (uint)sec.RawData.Length;
                if (maxRaw > 0 && (ulong)sec.VirtualAddress + maxRaw > peFile.SizeOfImage)
                    throw new InvalidDataException(
                        $"PE32 section {sec.Name} (RVA 0x{sec.VirtualAddress:X8}, size 0x{maxRaw:X8}) in {peFile.FileName} exceeds SizeOfImage 0x{peFile.SizeOfImage:X8}");
            }

            var delta = loadBase - peFile.ImageBase;
            if (delta != 0)
            {
                // Rebasing needs relocations: an image linked /FIXED (IMAGE_FILE_RELOCS_STRIPPED) or without a .reloc
                // section would run with every absolute address still pointing at its preferred base
                const ushort IMAGE_FILE_RELOCS_STRIPPED = 0x0001;
                if ((peFile.Characteristics & IMAGE_FILE_RELOCS_STRIPPED) != 0 || peFile.BaseRelocations.Count == 0)
                    throw new InvalidDataException(
                        $"PE32 image {peFile.FileName} can't load at its preferred base 0x{peFile.ImageBase:X8} and has no relocations to rebase it to 0x{loadBase:X8}");

                foreach (var reloc in peFile.BaseRelocations)
                {
                    var width = reloc.Type switch
                    {
                        PEFile.IMAGE_REL_BASED_HIGHLOW => 4u,
                        PEFile.IMAGE_REL_BASED_HIGH or PEFile.IMAGE_REL_BASED_LOW => 2u,
                        // HIGHADJ needs the following entry's low half, which the parser doesn't keep, and other types
                        // aren't x86: fail the load rather than run with addresses left at the old base
                        _ => throw new InvalidDataException(
                            $"PE32 relocation type {reloc.Type} at RVA 0x{reloc.Rva:X8} in {peFile.FileName} isn't supported, so the image can't be rebased")
                    };
                    if ((ulong)reloc.Rva + width > peFile.SizeOfImage)
                        throw new InvalidDataException(
                            $"PE32 relocation RVA 0x{reloc.Rva:X8} in {peFile.FileName} exceeds SizeOfImage 0x{peFile.SizeOfImage:X8}");
                }
            }

            if (collision || (loadBase <= _nextImageAddress && (ulong)loadBase + alignedSize > _nextImageAddress))
                _nextImageAddress = (uint)(loadBase + alignedSize);

            peFile.LoadedImageBase = loadBase;
            for (var p = loadBase >> 16; p <= (uint)(((ulong)loadBase + alignedSize - 1) >> 16); p++)
                _imagePages[p] = true;

            // Allocate and zero the entire virtual image
            EnsureRange(loadBase, peFile.SizeOfImage);
            FillBytes32(loadBase, (int)peFile.SizeOfImage, 0);

            // Copy PE headers (MSVC CRT validates MZ/PE headers at ImageBase during DllMain)
            var headerBytes = (int)Math.Min(Math.Min(peFile.SizeOfHeaders, peFile.SizeOfImage), (uint)peFile.FileContent.Length);
            if (headerBytes > 0)
                SetBytes32(loadBase, peFile.FileContent.AsSpan(0, headerBytes));

            // Map each section: like the Windows loader, only min(SizeOfRawData, VirtualSize) bytes; the rest of the raw
            // data is file-alignment padding that could overwrite the start of the next section
            foreach (var sec in peFile.Sections)
            {
                var length = sec.VirtualSize != 0 ? Math.Min((uint)sec.RawData.Length, sec.VirtualSize) : (uint)sec.RawData.Length;
                if (length > 0)
                    SetBytes32(loadBase + sec.VirtualAddress, sec.RawData.AsSpan(0, (int)length));
            }

            // Apply base relocations if loaded at a different address than preferred ImageBase
            if (delta != 0)
            {
                foreach (var reloc in peFile.BaseRelocations)
                {
                    var targetAddr = loadBase + reloc.Rva;
                    switch (reloc.Type)
                    {
                        case PEFile.IMAGE_REL_BASED_HIGHLOW:
                            SetDWord32(targetAddr, GetDWord32(targetAddr) + delta);
                            break;
                        case PEFile.IMAGE_REL_BASED_HIGH: // high 16 bits of a 32-bit address
                            SetWord32(targetAddr, (ushort)(GetWord32(targetAddr) + (delta >> 16)));
                            break;
                        case PEFile.IMAGE_REL_BASED_LOW: // low 16 bits
                            SetWord32(targetAddr, (ushort)(GetWord32(targetAddr) + delta));
                            break;
                    }
                }
            }

            return loadBase;
        }

        // *** Flat 32-bit Read / Write Operations ***

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte GetByte32(uint address) => GetPageForAccess(address)[address & PAGE_MASK];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetByte32(uint address, byte value)
        {
            GetPageForAccess(address)[address & PAGE_MASK] = value;
            InvalidateCode(address, 1);
        }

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
                InvalidateCode(address, sizeof(ushort));
                return;
            }

            GetPageForAccess(address + 1); // fault (or commit a stack page) before writing anything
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
                InvalidateCode(address, sizeof(uint));
                return;
            }

            GetPageForAccess(address + 3); // fault (or commit a stack page) before writing anything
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
                InvalidateCode(address, sizeof(ulong));
                return;
            }

            GetPageForAccess(address + 7); // fault (or commit a stack page) before writing anything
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
            if (data.Length == 0)
                return;
            InvalidateCode(address, data.Length);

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
            if (count <= 0)
                return;
            InvalidateCode(address, count);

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

        /// <summary>
        ///     Copies count bytes from source to destination with memmove semantics (overlap-safe), page by page
        /// </summary>
        public void CopyBytes32(uint destination, uint source, int count)
        {
            if (count <= 0)
                return;
            InvalidateCode(destination, count);

            // Copy backwards when the destination overlaps the end of the source, so source bytes aren't
            // overwritten before they're read
            var backwards = destination > source && destination - source < (uint)count;
            var done = 0;
            while (done < count)
            {
                var remaining = count - done;
                int chunk;
                uint src, dst;
                if (!backwards)
                {
                    src = source + (uint)done;
                    dst = destination + (uint)done;
                    chunk = Math.Min(remaining, Math.Min(PAGE_SIZE - (int)(src & PAGE_MASK), PAGE_SIZE - (int)(dst & PAGE_MASK)));
                }
                else
                {
                    var srcEnd = source + (uint)remaining; // exclusive
                    var dstEnd = destination + (uint)remaining;
                    chunk = Math.Min(remaining, Math.Min((int)((srcEnd - 1) & PAGE_MASK) + 1, (int)((dstEnd - 1) & PAGE_MASK) + 1));
                    src = srcEnd - (uint)chunk;
                    dst = dstEnd - (uint)chunk;
                }

                var srcPage = GetPageForAccess(src);
                var dstPage = GetPageForAccess(dst);
                Buffer.BlockCopy(srcPage, (int)(src & PAGE_MASK), dstPage, (int)(dst & PAGE_MASK), chunk);
                done += chunk;
            }
        }

        /// <summary>
        ///     Stores count elements of width bytes (1, 2 or 4) holding value, starting at address
        /// </summary>
        public void FillPattern32(uint address, int count, int width, uint value)
        {
            if (width != 1 && width != 2 && width != 4)
                throw new ArgumentOutOfRangeException(nameof(width), $"Element width must be 1, 2, or 4 (got {width})");
            if (count <= 0)
                return;

            var totalLong = (long)count * width;
            if (totalLong > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(count),
                    $"FillPattern32 byte count {totalLong} exceeds Int32.MaxValue");
            var total = (int)totalLong;

            if (width == 1 || (width == 2 && (byte)value == (byte)(value >> 8)) ||
                (width == 4 && value == (byte)value * 0x01010101u))
            {
                FillBytes32(address, total, (byte)value);
                return;
            }

            InvalidateCode(address, total);
            var written = 0;
            while (written < total)
            {
                var cur = address + (uint)written;
                var off = (int)(cur & PAGE_MASK);
                var elements = Math.Min((total - written) / width, (PAGE_SIZE - off) / width);
                if (elements == 0)
                {
                    // Element straddles a page boundary
                    if (width == 2) SetWord32(cur, (ushort)value);
                    else SetDWord32(cur, value);
                    written += width;
                    continue;
                }

                var span = GetPageForAccess(cur).AsSpan(off, elements * width);
                if (width == 2) MemoryMarshal.Cast<byte, ushort>(span).Fill((ushort)value);
                else MemoryMarshal.Cast<byte, uint>(span).Fill(value);
                written += elements * width;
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Instruction GetInstruction32(uint eip)
        {
            var subpages = _decodeCache[eip >> 16];
            if (subpages != null)
            {
                var entries = subpages[(eip >> CODE_SUBPAGE_SHIFT) & (CODE_SUBPAGES_PER_PAGE - 1)];
                if (entries != null)
                {
                    ref var cached = ref entries[eip & CODE_SUBPAGE_MASK];
                    if (cached.Length != 0)
                        return cached;
                }
            }

            return DecodeAndCache(eip);
        }

        /// <summary>
        ///     Whether the most recent (uncached) decode needed bytes from an unmapped page. Invalid decodes are never cached,
        ///     so for an INVALID instruction this always describes how that instruction was decoded.
        /// </summary>
        public bool LastDecodeHitUnmappedMemory { get; private set; }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private Instruction DecodeAndCache(uint eip)
        {
            _codeReader.Reset(eip, MAX_INSTRUCTION_LENGTH);
            _decoder.IP = eip;
            _decoder.Decode(out var instruction);
            LastDecodeHitUnmappedMemory = _codeReader.HitUnmappedMemory;

            // Executing an unmapped page (a NULL or stale function pointer) is an access violation, not an unsupported
            // opcode. (An instruction that only runs into an unmapped page decodes as INVALID, uncached; CpuCore32
            // reports that case as an access violation too.)
            if (_pages[eip >> 16] == null)
            {
                ClearCachedInstruction(eip);
                throw new AccessViolationException($"Execution of unmapped 32-bit memory at 0x{eip:X8}");
            }

            // Don't cache an invalid decode or one that ran off mapped memory; also clear any stale entry (e.g. via Recompile)
            if (instruction.Length == 0 || instruction.IsInvalid || _decoder.LastError != DecoderError.None || _pages[eip >> 16] == null)
            {
                ClearCachedInstruction(eip);
                return instruction;
            }

            var lastByte = eip + (uint)instruction.Length - 1;
            if (lastByte < eip || _pages[lastByte >> 16] == null)
            {
                ClearCachedInstruction(eip);
                return instruction;
            }

            GetOrCreateCodeSubpage(eip)[eip & CODE_SUBPAGE_MASK] = instruction;

            // Mark the subpage the instruction runs into, so a write there invalidates this entry too
            if ((lastByte >> CODE_SUBPAGE_SHIFT) != (eip >> CODE_SUBPAGE_SHIFT))
                GetOrCreateCodeSubpage(lastByte);

            return instruction;
        }

        private void ClearCachedInstruction(uint eip)
        {
            var subpages = _decodeCache[eip >> 16];
            var entries = subpages?[(eip >> CODE_SUBPAGE_SHIFT) & (CODE_SUBPAGES_PER_PAGE - 1)];
            if (entries != null)
                entries[eip & CODE_SUBPAGE_MASK] = default;
        }

        private Instruction[] GetOrCreateCodeSubpage(uint address)
        {
            var subpages = _decodeCache[address >> 16] ??= new Instruction[CODE_SUBPAGES_PER_PAGE][];
            return subpages[(address >> CODE_SUBPAGE_SHIFT) & (CODE_SUBPAGES_PER_PAGE - 1)] ??= new Instruction[CODE_SUBPAGE_SIZE];
        }

        /// <summary>
        ///     Called on every write: drops cached instructions if [address, address + length) touches code
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void InvalidateCode(uint address, int length)
        {
            var firstPage = address >> 16;
            var lastPage = (uint)(address + length - 1) >> 16;
            if (lastPage == firstPage)
            {
                if (_decodeCache[firstPage] != null)
                    InvalidateCodeSlow(address, length);
                return;
            }

            InvalidateCodeMultiPage(address, length);
        }

        /// <summary>
        ///     A write spanning several 64KB pages: any page in between may hold cached code, not just the ends
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void InvalidateCodeMultiPage(uint address, int length)
        {
            var page = address >> 16;
            var lastPage = (uint)(address + length - 1) >> 16;
            while (true)
            {
                if (_decodeCache[page] != null)
                {
                    InvalidateCodeSlow(address, length);
                    return;
                }

                if (page == lastPage)
                    return;
                page = (page + 1) & 0xFFFF;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void InvalidateCodeSlow(uint address, int length)
        {
            const uint SubpageMask = 0xFFFFFu;
            var first = address >> CODE_SUBPAGE_SHIFT;
            var last = (uint)(address + length - 1) >> CODE_SUBPAGE_SHIFT;

            for (var subpage = first; ; subpage = (subpage + 1) & SubpageMask)
            {
                var subpages = _decodeCache[subpage >> 4];
                if (subpages != null && subpages[subpage & 0xF] != null)
                {
                    subpages[subpage & 0xF] = null;

                    // Instructions starting in the last 14 bytes of the previous subpage may run into this one
                    var prevSubpage = (subpage - 1) & SubpageMask;
                    var prevSubpages = _decodeCache[prevSubpage >> 4];
                    var prev = prevSubpages?[prevSubpage & 0xF];
                    if (prev != null)
                        Array.Clear(prev, CODE_SUBPAGE_SIZE - (MAX_INSTRUCTION_LENGTH - 1), MAX_INSTRUCTION_LENGTH - 1);
                }

                if (subpage == last)
                    break;
            }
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
            DecodeAndCache(ToFlat(segment, instructionPointer));

        /// <summary>
        ///     Rounds an allocation up to its size class: 8-byte aligned, four classes per power of two (at most 25% waste)
        ///     up to 0xFF00 bytes, and whole 64KB pages above that
        /// </summary>
        internal static uint SizeClass(uint size)
        {
            if (size <= 16)
                return 16;
            if (size > 0xFFFF0000u)
                throw new ArgumentOutOfRangeException(nameof(size), $"Allocation size 0x{size:X8} overflows 64KB page alignment");
            if (size > 0xFF00)
                return (uint)(((ulong)size + PAGE_MASK) & ~(ulong)PAGE_MASK);

            var shift = 31 - System.Numerics.BitOperations.LeadingZeroCount(size - 1);
            var step = Math.Max(8u, 1u << (shift - 2));
            return Math.Min((size + step - 1) & ~(step - 1), 0xFF00u);
        }

        /// <summary>
        ///     AllocateVariable for blocks that may exceed 64KB (e.g. per-channel arrays with many channels); the memory is zeroed
        /// </summary>
        public FarPtr AllocateLargeVariable(string name, uint size, bool declarePointer = false)
        {
            if (TryGetVariablePointer(name, out var existing))
            {
                _logger?.Warn($"Attempted to re-allocate variable: {name}");
                return existing;
            }

            var pointer = Malloc(size);
            if (pointer.IsNull())
                throw new OutOfMemoryException($"Unable to allocate {size} bytes for {name} in 32-bit flat heap");

            RegisterVariable(name, pointer, declarePointer);
            return pointer;
        }

        /// <summary>
        ///     Pointers stored in flat memory are 32-bit flat addresses, so arithmetic on them must carry past 64KB
        /// </summary>
        public FarPtr GetPointer(ushort segment, ushort offset) => FarPtr.FromUInt32(GetDWord32(ToFlat(segment, offset)));

        public FarPtr GetPointer(FarPtr pointer) => FarPtr.FromUInt32(GetDWord32(pointer.ToUInt32()));

        public override FarPtr Malloc(uint size)
        {
            if (size == 0)
                size = 4;

            if (size > HEAP_END - HEAP_BASE)
            {
                _logger?.Warn($"Failed to allocate {size} bytes in 32-bit flat heap");
                return FarPtr.Empty;
            }

            var classSize = SizeClass(size);

            // Reuse a freed block of the same class, zeroed like fresh heap memory
            if (_freeBlocks.TryGetValue(classSize, out var freeList) && freeList.Count > 0)
            {
                var reused = freeList.Pop();
                FillBytes32(reused, (int)classSize, 0);
                _blockClassSizes[reused] = classSize;
                _allocatedSizes[reused] = (int)size;
                return FarPtr.FromUInt32(reused);
            }

            var candidate = _nextHeapAddress;
            uint addr;
            while (true)
            {
                // Keep allocations <= 0xFF00 within a single 64KB page so FarPtr offset math never wraps
                if (classSize <= 0xFF00)
                {
                    var pageOff = candidate & PAGE_MASK;
                    if (pageOff + classSize > PAGE_SIZE)
                        candidate = (candidate & ~0xFFFFu) + PAGE_SIZE + 8;
                }

                if ((ulong)candidate + classSize > HEAP_END)
                {
                    _logger?.Warn($"Failed to allocate {size} bytes in 32-bit flat heap");
                    return FarPtr.Empty;
                }

                // Skip over any PE image mapped inside the heap range
                addr = candidate;
                var lastPage = (addr + classSize - 1) >> 16;
                var imagePage = -1;
                for (var p = addr >> 16; p <= lastPage; p++)
                {
                    if (_imagePages[p])
                    {
                        imagePage = (int)p;
                        break;
                    }
                }

                if (imagePage < 0)
                    break;

                var next = (uint)imagePage + 1;
                while (next < 0x10000 && _imagePages[next])
                    next++;
                if (next >= (HEAP_END >> 16))
                {
                    _logger?.Warn($"Failed to allocate {size} bytes in 32-bit flat heap");
                    return FarPtr.Empty;
                }

                candidate = (next << 16) + 8;
            }

            _nextHeapAddress = addr + classSize;
            EnsureRange(addr, classSize);
            _blockClassSizes[addr] = classSize;
            _allocatedSizes[addr] = (int)size;
            return FarPtr.FromUInt32(addr);
        }

        /// <summary>
        ///     Resizes a live heap block without moving it, when the new size fits its size class (HeapReAlloc with
        ///     HEAP_REALLOC_IN_PLACE_ONLY). The block's contents are left as they are.
        /// </summary>
        public bool TryResizeInPlace(FarPtr ptr, uint newSize)
        {
            if (ptr == null || ptr.IsNull())
                return false;

            var addr = ptr.ToUInt32();
            if (_hostOwnedBlocks.Contains(addr) || !_blockClassSizes.TryGetValue(addr, out var classSize) || Math.Max(newSize, 1u) > classSize)
                return false;

            _allocatedSizes[addr] = (int)Math.Max(newSize, 1u);
            return true;
        }

        /// <summary>
        ///     Returns a heap block for reuse. Pointers that aren't live heap blocks (already freed, static data) are ignored
        /// </summary>
        public override void Free(FarPtr ptr)
        {
            if (ptr == null || ptr.IsNull())
                return;

            var addr = ptr.ToUInt32();
            if (_hostOwnedBlocks.Contains(addr))
            {
                // A host variable (PRFBUF, USER32, a getmsg/l2as result buffer, ...): the host keeps using it, so handing
                // it back out would let later allocations overlap host data
                _logger?.Warn($"Ignoring free of host-owned 32-bit block 0x{addr:X8}");
                return;
            }

            if (!_blockClassSizes.Remove(addr, out var classSize))
                return;

            _allocatedSizes.Remove(addr);
            if (!_freeBlocks.TryGetValue(classSize, out var freeList))
                _freeBlocks[classSize] = freeList = new Stack<uint>();
            freeList.Push(addr);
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
            _blockClassSizes.Clear();
            _freeBlocks.Clear();
            _hostOwnedBlocks.Clear();
            Array.Clear(_imagePages);
            _bigMemoryBlocks.Clear();
            Array.Clear(_decodeCache, 0, _decodeCache.Length);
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
