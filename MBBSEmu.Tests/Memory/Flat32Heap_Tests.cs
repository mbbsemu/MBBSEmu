using FluentAssertions;
using MBBSEmu.Disassembler;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using MBBSEmu.Resources;
using System;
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
    }
}
