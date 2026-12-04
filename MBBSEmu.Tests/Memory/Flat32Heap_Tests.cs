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
}
}
