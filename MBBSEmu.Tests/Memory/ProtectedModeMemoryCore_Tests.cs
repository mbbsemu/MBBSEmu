using FluentAssertions;
using MBBSEmu.CPU;
using MBBSEmu.DependencyInjection;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using System;
using System.Text;
using Xunit;

namespace MBBSEmu.Tests.Memory
{
    public class ProtectedModeMemoryCore_Tests : TestBase
    {
        private readonly IMessageLogger _logger = new ServiceResolver().GetService<LogFactory>().GetLogger<MessageLogger>();

        [Fact]
        public void EndOfSegmentString()
        {
            ushort segment = 1;
            var memoryCore = new ProtectedModeMemoryCore(_logger);
            memoryCore.AddSegment(segment);

            var testString = new string('X', 5) + "\0";
            var testStringOffset = (ushort)(ushort.MaxValue - testString.Length + 1);

            (memoryCore as IMemoryCore).SetArray(1, testStringOffset, Encoding.ASCII.GetBytes(testString));

            var stringFromMemory = Encoding.ASCII.GetString((memoryCore as IMemoryCore).GetString(1, testStringOffset, stripNull: false));

            stringFromMemory.Should().Be(testString);
        }

        [Fact]
        public void MultiSegmentAllocation()
        {
            var memoryCore = new ProtectedModeMemoryCore(_logger);
            var data1 = memoryCore.Malloc(0xFF00);
            data1.Should().NotBeNull();

            var data2 = memoryCore.Malloc(0xFF00);
            data2.Should().NotBeNull();
            data2.Segment.Should().NotBe(data1.Segment);

            var data3 = memoryCore.Malloc(0xFF00);
            data3.Should().NotBeNull();
            data3.Segment.Should().NotBe(data2.Segment);
            data3.Segment.Should().NotBe(data1.Segment);
        }

        [Fact]
        public void ProtectedMode_GetMemorySegment_ReturnsLogicalLength()
        {
            var memoryCore = new ProtectedModeMemoryCore(_logger);
            memoryCore.AddSegment(1);
            Assert.Equal(0x10000, memoryCore.GetMemorySegment(1).Length);
        }

        [Fact]
        public void AddSegment_ReusedOrdinal_Clears_Previous_Bytes_Beyond_New_Data()
        {
            var memoryCore = new ProtectedModeMemoryCore(_logger);
            memoryCore.AddSegment(2);
            memoryCore.SetByte(2, 32, 0x7F);

            var segment = new Disassembler.Artifacts.Segment
            {
                Ordinal = 2,
                Data = [0xAA, 0xBB],
                Flag = (ushort)Disassembler.Artifacts.EnumSegmentFlags.Data
            };
            memoryCore.AddSegment(segment);

            Assert.Equal(0xAA, memoryCore.GetByte(2, 0));
            Assert.Equal(0xBB, memoryCore.GetByte(2, 1));
            Assert.Equal(0x00, memoryCore.GetByte(2, 32));
        }

        [Fact]
        public void ShortSegment_OutOfBounds_Access_Throws()
        {
            var memoryCore = new ProtectedModeMemoryCore(_logger);
            memoryCore.AddSegment(1);
            var shortSeg = memoryCore.AllocateRealModeSegment(16);

            using var cpu = new CpuCore(_logger);
            cpu.Reset(memoryCore, null, null, null);
            cpu.CS = 1;
            cpu.DS = shortSeg.Segment;
            // MOV AL, [0x0020] (A0 20 00)
            memoryCore.SetArray(1, 0, new byte[] { 0xA0, 0x20, 0x00, 0xF4 });

            Assert.Throws<ArgumentOutOfRangeException>(() => cpu.Tick());
        }

        [Fact]
        public void ProtectedMode_WordAccessAt0xFFFF_FaultsInsteadOfAccessingGuardBytes()
        {
            var memoryCore = new ProtectedModeMemoryCore(_logger);
            memoryCore.AddSegment(1);
            memoryCore.AddSegment(2);
            using var cpu = new CpuCore(_logger);
            cpu.Reset(memoryCore, null, null, null);
            cpu.CS = 1;
            cpu.DS = 2;

            // 1. MOV AX, [0xFFFF] (A1 FF FF)
            memoryCore.SetArray(1, 0, new byte[] { 0xA1, 0xFF, 0xFF, 0xF4 });
            Assert.Throws<ArgumentOutOfRangeException>(() => cpu.Run());

            // 2. MOV [0xFFFF], AX (A3 FF FF)
            cpu.IP = 0;
            memoryCore.SetArray(1, 0, new byte[] { 0xA3, 0xFF, 0xFF, 0xF4 });
            Assert.Throws<ArgumentOutOfRangeException>(() => cpu.Run());

            // 3. MOV BX, [SI] with SI=0xFFFF (8B 1C)
            cpu.IP = 0;
            cpu.SI = 0xFFFF;
            memoryCore.SetArray(1, 0, new byte[] { 0x8B, 0x1C, 0xF4 });
            Assert.Throws<ArgumentOutOfRangeException>(() => cpu.Run());

            // 4. STOSW with DI=0xFFFF (AB)
            memoryCore.AddSegment(3);
            cpu.ES = 3;
            cpu.DI = 0xFFFF;
            cpu.IP = 0;
            memoryCore.SetArray(1, 0, new byte[] { 0xAB, 0xF4 });
            Assert.Throws<ArgumentOutOfRangeException>(() => cpu.Run());
        }

        [Fact]
        public void SegmentEnd_StraddlingWordAndDWord_ThrowsArgumentOutOfRangeException()
        {
            var memoryCore = new ProtectedModeMemoryCore(_logger);
            memoryCore.AddSegment(1); // 65,536-byte segment (0x0000..0xFFFF)

            // Word access at 0xFFFE is valid (bytes 0xFFFE..0xFFFF); 0xFFFF straddles segment end and throws
            memoryCore.SetWord(1, 0xFFFE, 0x1234);
            Assert.Equal(0x1234, memoryCore.GetWord(1, 0xFFFE));
            Assert.Throws<ArgumentOutOfRangeException>(() => memoryCore.GetWord(1, 0xFFFF));
            Assert.Throws<ArgumentOutOfRangeException>(() => memoryCore.SetWord(1, 0xFFFF, 0x1234));

            // DWord access at 0xFFFC is valid (bytes 0xFFFC..0xFFFF); 0xFFFD..0xFFFF straddle segment end and throw
            memoryCore.SetDWord(1, 0xFFFC, 0x12345678u);
            Assert.Equal(0x12345678u, memoryCore.GetDWord(1, 0xFFFC));
            Assert.Throws<ArgumentOutOfRangeException>(() => memoryCore.GetDWord(1, 0xFFFD));
            Assert.Throws<ArgumentOutOfRangeException>(() => memoryCore.GetDWord(1, 0xFFFE));
            Assert.Throws<ArgumentOutOfRangeException>(() => memoryCore.GetDWord(1, 0xFFFF));
            Assert.Throws<ArgumentOutOfRangeException>(() => memoryCore.SetDWord(1, 0xFFFD, 0x12345678u));

            // Default AllocateRealModeSegment() creates a 0xFFFF-byte segment (valid byte offsets 0x0000..0xFFFE),
            // so a 2-byte word access at 0xFFFE has only 1 byte remaining and throws ArgumentOutOfRangeException
            var defaultRealSeg = memoryCore.AllocateRealModeSegment();
            memoryCore.SetWord(defaultRealSeg.Segment, 0xFFFD, 0xABCD);
            Assert.Equal(0xABCD, memoryCore.GetWord(defaultRealSeg.Segment, 0xFFFD));
            Assert.Throws<ArgumentOutOfRangeException>(() => memoryCore.GetWord(defaultRealSeg.Segment, 0xFFFE));
            Assert.Throws<ArgumentOutOfRangeException>(() => memoryCore.SetWord(defaultRealSeg.Segment, 0xFFFE, 0xABCD));
        }
    }
}
