using FluentAssertions;
using MBBSEmu.CPU;
using MBBSEmu.DependencyInjection;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using System.Text;
using Xunit;

namespace MBBSEmu.Tests.Memory
{
    public class RealModeMemoryCore_Tests : TestBase
    {
        private readonly IMessageLogger _logger = new ServiceResolver().GetService<LogFactory>().GetLogger<MessageLogger>();

        /// <summary>
        ///     Allocates three pointers, verifies they all exist on segments (offsets 0), frees
        ///     them all and then verifies the next allocations returns the original allocation
        ///     address.
        /// </summary>
        [Fact]
        public void AllocationAndFree()
        {
            var memoryCore = new RealModeMemoryCore(_logger);

            var ptr1 = memoryCore.Malloc(256);
            ptr1.Offset.Should().Be(0);

            var ptr2 = memoryCore.Malloc(512);
            ptr2.Offset.Should().Be(0);
            (ptr2.Segment - ptr1.Segment).Should().Be(256 / 16);

            var ptr3 = memoryCore.Malloc(512);
            ptr3.Offset.Should().Be(0);
            (ptr3.Segment - ptr2.Segment).Should().Be(512 / 16);

            memoryCore.Free(ptr2);
            memoryCore.Free(ptr1);
            memoryCore.Free(ptr3);

            var ptr = memoryCore.Malloc(0);
            ptr.Should().Be(ptr1);
        }

        [Fact]
        public void VariableAllocation()
        {
            var memoryCore = new RealModeMemoryCore(_logger);

            memoryCore.TryGetVariablePointer("TEST", out var ptr).Should().BeFalse();
            ptr = memoryCore.AllocateVariable("TEST", 16);
            ptr.IsNull().Should().BeFalse();
            ptr.Offset.Should().Be(0);

            memoryCore.TryGetVariablePointer("TEST", out var ptr2).Should().BeTrue();
            ptr2.Should().Be(ptr);

            var ptr3 = memoryCore.GetOrAllocateVariablePointer("TEST", 16);
            ptr3.Should().Be(ptr);

            var ptr4 = memoryCore.GetOrAllocateVariablePointer("ANOTHER", 16);
            ptr4.Should().NotBe(ptr);
            ptr4.Offset.Should().Be(0);
        }

        [Fact]
        public void MemoryMap_Byte()
        {
            var memoryCore = new RealModeMemoryCore(_logger);
            // these two point to the same physical address
            var ptr1 = new FarPtr(0x6002, 0x12);
            var ptr2 = new FarPtr(0x6003, 2);

            (memoryCore as IMemoryCore).SetByte(ptr1, 0x10);
            (memoryCore as IMemoryCore).GetByte(ptr1).Should().Be(0x10);
            (memoryCore as IMemoryCore).GetByte(ptr2).Should().Be(0x10);
        }

        [Fact]
        public void MemoryMap_Word()
        {
            var memoryCore = new RealModeMemoryCore(_logger);
            // these two point to the same physical address
            var ptr1 = new FarPtr(0x6002, 0x12);
            var ptr2 = new FarPtr(0x6003, 2);

            (memoryCore as IMemoryCore).SetWord(ptr1, 0x1020);
            (memoryCore as IMemoryCore).GetWord(ptr1).Should().Be(0x1020);
            (memoryCore as IMemoryCore).GetWord(ptr2).Should().Be(0x1020);
        }

        [Fact]
        public void MemoryMap_DWord()
        {
            var memoryCore = new RealModeMemoryCore(_logger);
            // these two point to the same physical address
            var ptr1 = new FarPtr(0x6002, 0x12);
            var ptr2 = new FarPtr(0x6003, 2);

            (memoryCore as IMemoryCore).SetDWord(ptr1, 0x10203040);
            (memoryCore as IMemoryCore).GetDWord(ptr1).Should().Be(0x10203040);
            (memoryCore as IMemoryCore).GetDWord(ptr2).Should().Be(0x10203040);
        }

        [Fact]
        public void MemoryMap_Array()
        {
            var bytes = new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50, 0x60 };
            var memoryCore = new RealModeMemoryCore(_logger);
            // these two point to the same physical address
            var ptr1 = new FarPtr(0x6002, 0x12);
            var ptr2 = new FarPtr(0x6003, 2);

            (memoryCore as IMemoryCore).SetArray(ptr1, bytes);
            (memoryCore as IMemoryCore).GetArray(ptr1, (ushort)bytes.Length).ToArray().Should().BeEquivalentTo(bytes);
            (memoryCore as IMemoryCore).GetArray(ptr2, (ushort)bytes.Length).ToArray().Should().BeEquivalentTo(bytes);
        }

        [Fact]
        public void MemoryMap_StringNoStripNull()
        {
            var str = "This is a test\0";
            var memoryCore = new RealModeMemoryCore(_logger);
            // these two point to the same physical address
            var ptr1 = new FarPtr(0x6002, 0x12);
            var ptr2 = new FarPtr(0x6003, 2);

            (memoryCore as IMemoryCore).SetArray(ptr1, Encoding.ASCII.GetBytes(str));
            Encoding.ASCII.GetString((memoryCore as IMemoryCore).GetString(ptr1, stripNull: false)).Should().Be(str);
            Encoding.ASCII.GetString((memoryCore as IMemoryCore).GetString(ptr2, stripNull: false)).Should().Be(str);
        }

        [Fact]
        public void MemoryMap_StringStripNull()
        {
            var str = "This is a test";
            var memoryCore = new RealModeMemoryCore(_logger);
            // these two point to the same physical address
            var ptr1 = new FarPtr(0x6002, 0x12);
            var ptr2 = new FarPtr(0x6003, 2);

            (memoryCore as IMemoryCore).SetArray(ptr1, Encoding.ASCII.GetBytes(str + "\0"));
            Encoding.ASCII.GetString((memoryCore as IMemoryCore).GetString(ptr1, stripNull: true)).Should().Be(str);
            Encoding.ASCII.GetString((memoryCore as IMemoryCore).GetString(ptr2, stripNull: true)).Should().Be(str);
        }

        [Fact]
        public void RealMode_GetMemorySegment_ReturnsLogicalLength()
        {
            var realMemory = new RealModeMemoryCore(logger: null);
            Assert.Equal(RealModeMemoryCore.MAX_REAL_MODE_MEMORY + 65536, realMemory.GetMemorySegment(0).Length);
        }

        [Fact]
        public void RealMode_WordAccessAt0xFFFF_WithNonZeroSegment_AccessesCorrectSegment()
        {
            var realMemory = new RealModeMemoryCore(logger: null);
            using var cpu = new CpuCore(logger: null);
            cpu.Reset(realMemory, null, null, null);
            cpu.Registers.CS = 0x3000;
            cpu.Registers.DS = 0x2000;
            cpu.Registers.IP = 0;
            cpu.Registers.AX = 0xBEEF;

            // A3 FF FF (MOV [0xFFFF], AX), B8 00 00 (MOV AX, 0), A1 FF FF (MOV AX, [0xFFFF]), F4 (HLT)
            realMemory.SetArray(0x3000, 0, new byte[]
            {
                0xA3, 0xFF, 0xFF,
                0xB8, 0x00, 0x00,
                0xA1, 0xFF, 0xFF,
                0xF4
            });

            cpu.Run();

            Assert.Equal(0xBEEF, cpu.Registers.AX);
            Assert.Equal(0xBEEF, realMemory.GetWord(0x2000, 0xFFFF));
            Assert.Equal(0x0000, realMemory.GetWord(0x0000, 0xFFFF));
        }

        [Fact]
        public void RealMode_BoundaryStraddlingInstruction_ReadsLinearBytes_AndTruncatesIP()
        {
            var realModeMemory = new RealModeMemoryCore(logger: null);
            using var cpu = new CpuCore(logger: null);
            cpu.Reset(realModeMemory, null, null, null);
            cpu.CS = 0x1000;
            cpu.IP = 0xFFFF;

            // Populate 1000:0000..0001 with 0x99, 0x99 and 1000:0002 with HLT (0xF4)
            realModeMemory.SetByte(0x1000, 0x0000, 0x99);
            realModeMemory.SetByte(0x1000, 0x0001, 0x99);
            realModeMemory.SetByte(0x1000, 0x0002, 0xF4);

            // Place MOV AX, 0x1234 (B8 34 12) straddling 1000:FFFF into the following linear bytes (2000:0000..0001)
            realModeMemory.SetByte(0x1000, 0xFFFF, 0xB8);
            realModeMemory.SetByte(0x2000, 0x0000, 0x34);
            realModeMemory.SetByte(0x2000, 0x0001, 0x12);

            cpu.Run();

            Assert.Equal(0x1234, cpu.AX);
            Assert.Equal(0x0003, cpu.IP);
        }
    }
}
