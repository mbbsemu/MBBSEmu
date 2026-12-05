using FluentAssertions;
using MBBSEmu.Disassembler;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using MBBSEmu.Resources;
using System;
using System.Linq;
using Xunit;

namespace MBBSEmu.Tests.Memory
{
    public class Flat32Heap_Tests : TestBase
    {
        private readonly IMessageLogger _logger = new MessageLogger();

        [Theory]
        [InlineData(1u, 16u)]
        [InlineData(16u, 16u)]
        [InlineData(17u, 24u)]
        [InlineData(33u, 40u)]
        [InlineData(100u, 112u)]
        [InlineData(0xFF00u, 0xFF00u)]
        [InlineData(0xFE01u, 0xFF00u)]
        [InlineData(0xFF01u, 0x10000u)]
        [InlineData(0x18000u, 0x20000u)]
        public void SizeClass_RoundsUpWithinBounds(uint size, uint expected)
        {
            var cls = Flat32MemoryCore.SizeClass(size);
            cls.Should().Be(expected);
            (cls % 8).Should().Be(0u);
        }

        [Fact]
        public void Free_AllowsReuse_AndRepeatedChurnDoesNotGrowHeap()
        {
            var memory = new Flat32MemoryCore(_logger);
            var first = memory.Malloc(1000);
            memory.Free(first);

            for (var i = 0; i < 10000; i++)
            {
                var p = memory.Malloc(1000);
                p.ToUInt32().Should().Be(first.ToUInt32());
                memory.Free(p);
            }
        }

        [Fact]
        public void Free_UnknownOrDoubleFree_IsIgnored()
        {
            var memory = new Flat32MemoryCore(_logger);
            var a = memory.Malloc(64);
            memory.Free(a);
            memory.Free(a); // double free
            memory.Free(FarPtr.FromUInt32(0x10001234)); // not a heap block

            var b = memory.Malloc(64);
            var c = memory.Malloc(64);
            b.ToUInt32().Should().Be(a.ToUInt32());
            c.ToUInt32().Should().NotBe(a.ToUInt32(), "a double free must not hand the block out twice");
        }

        [Fact]
        public void Malloc_SkipsPeImageMappedInsideHeapRange()
        {
            // Rebase the test DLL into the heap range by patching OptionalHeader.ImageBase
            var rm = ResourceManager.GetTestResourceManager();
            var bytes = rm.GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            var peOffset = BitConverter.ToInt32(bytes, 0x3C);
            const uint imageBase = 0x20100000;
            BitConverter.GetBytes(imageBase).CopyTo(bytes, peOffset + 0x18 + 0x1C);

            var memory = new Flat32MemoryCore(_logger);
            var pe = new PEFile(_logger, "MBBSEMU32.DLL", bytes);
            memory.MapPEImage(pe).Should().Be(imageBase);
            var imageEnd = imageBase + ((pe.SizeOfImage + 0xFFFFu) & ~0xFFFFu);
            var imageCopy = memory.GetBytes32(imageBase, (int)pe.SizeOfImage).ToArray();

            // Allocate well past the image; no block may overlap it
            for (var i = 0; i < 64; i++)
            {
                var block = memory.Malloc(0xF000).ToUInt32();
                block.Should().NotBe(0u);
                (block + 0xF000 <= imageBase || block >= imageEnd).Should().BeTrue($"block 0x{block:X8} overlaps the image");
                memory.FillBytes32(block, 0xF000, 0xCC);
            }

            memory.GetBytes32(imageBase, (int)pe.SizeOfImage).ToArray().Should().Equal(imageCopy);
        }

        private static byte[] PatchedImage(uint imageBase)
        {
            var bytes = ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            var peOffset = BitConverter.ToInt32(bytes, 0x3C);
            BitConverter.GetBytes(imageBase).CopyTo(bytes, peOffset + 0x18 + 0x1C);
            return bytes;
        }

        [Theory]
        [InlineData(0x00200000u)] // inside the not-yet-committed stack
        [InlineData(0x00000000u)] // null page
        [InlineData(0xFE000000u)] // thunk region
        public void MapPEImage_PreferredBaseInReservedRange_IsRelocated(uint preferredBase)
        {
            var memory = new Flat32MemoryCore(_logger);
            var pe = new PEFile(_logger, "MBBSEMU32.DLL", PatchedImage(preferredBase));

            var loadBase = memory.MapPEImage(pe);

            loadBase.Should().NotBe(preferredBase);
            (loadBase >= Flat32MemoryCore.STACK_END && loadBase + pe.SizeOfImage <= Flat32MemoryCore.THUNK_BASE).Should().BeTrue();
            memory.GetWord32(loadBase).Should().Be(0x5A4D);
        }

        [Fact]
        public void MapPEImage_CopiesOnlyVirtualSizeOfEachSection()
        {
            var memory = new Flat32MemoryCore(_logger);
            var bytes = ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            var pe = new PEFile(_logger, "MBBSEMU32.DLL", bytes);
            var loadBase = memory.MapPEImage(pe);

            foreach (var sec in pe.Sections.Where(s => s.VirtualSize != 0 && s.RawData.Length > s.VirtualSize))
            {
                // Padding between VirtualSize and the next section (or the image end) must stay zero
                var nextStart = pe.Sections.Where(s => s.VirtualAddress > sec.VirtualAddress).Select(s => s.VirtualAddress)
                    .DefaultIfEmpty(pe.SizeOfImage).Min();
                var end = Math.Min(sec.VirtualAddress + (uint)sec.RawData.Length, nextStart);
                for (var rva = sec.VirtualAddress + sec.VirtualSize; rva < end; rva++)
                    memory.GetByte32(loadBase + rva).Should().Be(0, $"{sec.Name} padding at RVA 0x{rva:X}");
            }
        }

        [Fact]
        public void MapPEImage_NoFreeRange_ThrowsInsteadOfLooping()
        {
            var bytes = PatchedImage(0x10000000);
            var peOffset = BitConverter.ToInt32(bytes, 0x3C);
            BitConverter.GetBytes(0xF0000000u).CopyTo(bytes, peOffset + 0x18 + 0x38); // SizeOfImage
            var pe = new PEFile(_logger, "MBBSEMU32.DLL", bytes);

            Action map = () => new Flat32MemoryCore(_logger).MapPEImage(pe);
            map.Should().Throw<OutOfMemoryException>();
        }

        [Fact]
        public void PEFile_ExportCountsPastEndOfFile_AreClamped()
        {
            var bytes = ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            var good = new PEFile(_logger, "MBBSEMU32.DLL", bytes);
            var exportDirOffset = good.RvaToFileOffset(good.DataDirectories[0].VirtualAddress);

            BitConverter.GetBytes(0x7FFFFFFFu).CopyTo(bytes, exportDirOffset + 20); // NumberOfFunctions
            BitConverter.GetBytes(0x7FFFFFFFu).CopyTo(bytes, exportDirOffset + 24); // NumberOfNames
            var pe = new PEFile(_logger, "MBBSEMU32.DLL", bytes);

            pe.Exports.Should().Contain(e => e.Name == "_init__mbbsemu");
        }

        [Theory]
        [InlineData(0xFFFF0001u)]
        [InlineData(0xFFFFFFFFu)]
        [InlineData(0x60000000u)]
        public void Malloc_OversizedRequest_ReturnsNullWithoutCorruptingHeap(uint size)
        {
            var memory = new Flat32MemoryCore(_logger);
            var first = memory.Malloc(64);
            memory.SetDWord32(first.ToUInt32(), 0x11223344);

            memory.Malloc(size).IsNull().Should().BeTrue();

            var next = memory.Malloc(64);
            next.IsNull().Should().BeFalse();
            next.ToUInt32().Should().NotBe(first.ToUInt32());
            memory.GetDWord32(first.ToUInt32()).Should().Be(0x11223344u);
        }

        [Fact]
        public void Malloc_FailedLargeAllocation_DoesNotAdvanceBumpPointer()
        {
            var memory = new Flat32MemoryCore(_logger);
            var a = memory.Malloc(64);
            // Fails because it exceeds HEAP_END - HEAP_BASE (0x50000000) or remaining heap
            memory.Malloc(0x4FFFFF00u).IsNull().Should().BeTrue();

            // Heap bump pointer must still be right after `a`
            var b = memory.Malloc(64);
            b.ToUInt32().Should().Be(a.ToUInt32() + Flat32MemoryCore.SizeClass(64));
        }

        [Fact]
        public void PEFile_IsPE32_OverflowingPeOffset_ReturnsFalse()
        {
            var buf = new byte[0x80];
            buf[0] = (byte)'M';
            buf[1] = (byte)'Z';
            BitConverter.GetBytes(0x7FFFFFF0).CopyTo(buf, 0x3C);

            PEFile.IsPE32(buf).Should().BeFalse();
        }

        [Fact]
        public void PEFile_MalformedRelocBlockSize_TerminatesSafely()
        {
            var bytes = ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            var good = new PEFile(_logger, "MBBSEMU32.DLL", bytes);
            var relocOff = good.RvaToFileOffset(good.DataDirectories[5].VirtualAddress);
            relocOff.Should().BeGreaterOrEqualTo(0);

            // Block size >= 0x80000000 previously cast negative and caused an infinite loop
            BitConverter.GetBytes(0xFFFFFFF0u).CopyTo(bytes, relocOff + 4);
            var pe = new PEFile(_logger, "MBBSEMU32.DLL", bytes);
            pe.BaseRelocations.Should().BeEmpty();
        }

        [Fact]
        public void MapPEImage_HighPreferredBase_DoesNotExhaustNextImageAddress()
        {
            var memory = new Flat32MemoryCore(_logger);
            // Map one DLL at a very high valid preferred base just below THUNK_BASE
            var highPe = new PEFile(_logger, "HIGH.DLL", PatchedImage(0xFD000000u));
            memory.MapPEImage(highPe).Should().Be(0xFD000000u);

            // Two DLLs sharing preferred base 0x10000000: second must relocate right after 0x10000000, not fail OOM
            var pe1 = new PEFile(_logger, "A.DLL", PatchedImage(0x10000000u));
            var pe2 = new PEFile(_logger, "B.DLL", PatchedImage(0x10000000u));
            memory.MapPEImage(pe1).Should().Be(0x10000000u);
            var base2 = memory.MapPEImage(pe2);
            base2.Should().BeGreaterThan(0x10000000u);
            base2.Should().BeLessThan(0x20000000u);
        }

        [Fact]
        public void PEFile_ParseExports_DetectsForwarders()
        {
            var bytes = ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            var good = new PEFile(_logger, "MBBSEMU32.DLL", bytes);
            var exportDir = good.DataDirectories[0];
            var exportDirOff = good.RvaToFileOffset(exportDir.VirtualAddress);
            var funcTableRva = BitConverter.ToUInt32(bytes, exportDirOff + 28);
            var funcTableOff = good.RvaToFileOffset(funcTableRva);

            // Point export #0's function RVA inside the export directory (a forwarder string)
            var forwarderRva = exportDir.VirtualAddress + 40;
            BitConverter.GetBytes(forwarderRva).CopyTo(bytes, funcTableOff);
            var pe = new PEFile(_logger, "MBBSEMU32.DLL", bytes);

            var first = pe.Exports[0];
            first.Rva.Should().Be(0u);
            first.Forwarder.Should().NotBeNull();
        }

        [Fact]
        public void PEFile_BaseRelocationWrapping32Bit_ThrowsInvalidDataException()
        {
            var bytes = ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            var good = new PEFile(_logger, "MBBSEMU32.DLL", bytes);
            var relocOff = good.RvaToFileOffset(good.DataDirectories[5].VirtualAddress);
            relocOff.Should().BeGreaterOrEqualTo(0);

            // pageRva = 0xFFFFF800, blockSize = 10, entry = HIGHLOW(3) | 0x800 => 0xFFFFF800 + 0x800 overflows 32-bit to 0
            BitConverter.GetBytes(0xFFFFF800u).CopyTo(bytes, relocOff);
            BitConverter.GetBytes(10u).CopyTo(bytes, relocOff + 4);
            BitConverter.GetBytes((ushort)0x3800).CopyTo(bytes, relocOff + 8);

            Action parse = () => _ = new PEFile(_logger, "MBBSEMU32.DLL", bytes);
            parse.Should().Throw<System.IO.InvalidDataException>();
        }

        [Fact]
        public void PEFile_ZeroFirstThunkImportDescriptor_IsSkippedInsteadOfReadingHeader()
        {
            var bytes = ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            var good = new PEFile(_logger, "MBBSEMU32.DLL", bytes);
            var impOff = good.RvaToFileOffset(good.DataDirectories[1].VirtualAddress);
            impOff.Should().BeGreaterOrEqualTo(0);

            // Zero out OriginalFirstThunk and FirstThunk of first descriptor while keeping NameRva non-zero
            BitConverter.GetBytes(0u).CopyTo(bytes, impOff);
            BitConverter.GetBytes(0u).CopyTo(bytes, impOff + 16);

            var pe = new PEFile(_logger, "MBBSEMU32.DLL", bytes);
            pe.Imports.SelectMany(m => m.Entries).Should().NotContain(e => e.IatRva == 0u);
        }

        [Fact]
        public void MapPEImage_Rebased_AppliesHighAndLowRelocations()
        {
            var bytes = ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            var memory = new Flat32MemoryCore(_logger);
            memory.MapPEImage(new PEFile(_logger, "FIRST.DLL", bytes)); // takes the preferred base

            var pe = new PEFile(_logger, "SECOND.DLL", bytes);
            pe.BaseRelocations.Clear();
            pe.BaseRelocations.Add(new PEBaseRelocation { Rva = 0x40, Type = PEFile.IMAGE_REL_BASED_HIGH });
            pe.BaseRelocations.Add(new PEBaseRelocation { Rva = 0x44, Type = PEFile.IMAGE_REL_BASED_LOW });
            var loadBase = memory.MapPEImage(pe);
            var delta = loadBase - pe.ImageBase;
            delta.Should().NotBe(0u, "the second copy must be rebased");

            memory.GetWord32(loadBase + 0x40).Should().Be((ushort)(BitConverter.ToUInt16(bytes, 0x40) + (delta >> 16)));
            memory.GetWord32(loadBase + 0x44).Should().Be((ushort)(BitConverter.ToUInt16(bytes, 0x44) + delta));
        }

        [Fact]
        public void MapPEImage_Rebased_UnsupportedRelocationType_FailsTheLoad()
        {
            var bytes = ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            var memory = new Flat32MemoryCore(_logger);
            memory.MapPEImage(new PEFile(_logger, "FIRST.DLL", bytes));

            var pe = new PEFile(_logger, "SECOND.DLL", bytes);
            pe.BaseRelocations.Add(new PEBaseRelocation { Rva = 0x40, Type = PEFile.IMAGE_REL_BASED_HIGHADJ });
            Action map = () => memory.MapPEImage(pe);
            map.Should().Throw<System.IO.InvalidDataException>().WithMessage("*type 4*");
        }

        [Fact]
        public void Free_OfAHostVariable_IsIgnored()
        {
            var memory = new Flat32MemoryCore(_logger);
            var hostBuffer = memory.AllocateVariable("HOSTBUF", 64);
            var large = memory.AllocateLargeVariable("HOSTBIG", 0x20000);

            memory.Free(hostBuffer);
            memory.Free(large);
            memory.TryResizeInPlace(hostBuffer, 8).Should().BeFalse();

            memory.Malloc(64).ToUInt32().Should().NotBe(hostBuffer.ToUInt32(), "a host buffer must never be handed back out");
            memory.Malloc(0x20000).ToUInt32().Should().NotBe(large.ToUInt32());
        }

        [Fact]
        public void MapPEImage_RebaseWithoutRelocations_FailsTheLoad()
        {
            var bytes = ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            var memory = new Flat32MemoryCore(_logger);
            memory.MapPEImage(new PEFile(_logger, "FIRST.DLL", bytes)); // takes the preferred base

            var pe = new PEFile(_logger, "FIXED.DLL", bytes);
            pe.BaseRelocations.Clear(); // as if linked /FIXED
            Action map = () => memory.MapPEImage(pe);
            map.Should().Throw<System.IO.InvalidDataException>().WithMessage("*no relocations*");
        }
}
}
