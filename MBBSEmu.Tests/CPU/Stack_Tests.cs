using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Stack_Tests : CpuTestBase
    {
        [Fact]
        public void Push_Pop_Single_Value_Byte()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(0); //Stack Segment
            mbbsEmuCpuCore.Push(byte.MaxValue);
            Assert.Equal(byte.MaxValue, mbbsEmuCpuCore.Pop());
        }

        [Fact]
        public void Push_Pop_Single_Value_Ushort()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(0); //Stack Segment
            mbbsEmuCpuCore.Push(ushort.MaxValue);
            mbbsEmuCpuCore.Push(ushort.MaxValue - 1);
            Assert.Equal(ushort.MaxValue - 1, mbbsEmuCpuCore.Pop());
            Assert.Equal(ushort.MaxValue, mbbsEmuCpuCore.Pop());
        }

        [Fact]
        public void Push_Sp_Pushes_Original_Sp_And_Pop_Sp_Restores_Value()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(0);
            mbbsEmuCpuRegisters.SP = 0x1000;

            var instructions = new Assembler(16);
            instructions.push(sp);
            instructions.pop(ax);
            instructions.push(0x2000);
            instructions.pop(sp);
            CreateCodeSegment(instructions);

            mbbsEmuCpuCore.Tick(); // push sp
            Assert.Equal(0x0FFE, mbbsEmuCpuRegisters.SP);

            mbbsEmuCpuCore.Tick(); // pop ax
            Assert.Equal(0x1000, mbbsEmuCpuRegisters.AX);
            Assert.Equal(0x1000, mbbsEmuCpuRegisters.SP);

            mbbsEmuCpuCore.Tick(); // push 0x2000
            mbbsEmuCpuCore.Tick(); // pop sp
            Assert.Equal(0x2000, mbbsEmuCpuRegisters.SP);
        }

        [Fact]
        public void Pusha_Popa_RoundTripsRegisters_InFastAndFallbackPaths()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(0);
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            mbbsEmuCpuRegisters.CS = 1;
            mbbsEmuCpuRegisters.AX = 0x1111;
            mbbsEmuCpuRegisters.CX = 0x2222;
            mbbsEmuCpuRegisters.DX = 0x3333;
            mbbsEmuCpuRegisters.BX = 0x4444;
            mbbsEmuCpuRegisters.SP = 0x1000;
            mbbsEmuCpuRegisters.BP = 0x5555;
            mbbsEmuCpuRegisters.SI = 0x6666;
            mbbsEmuCpuRegisters.DI = 0x7777;

            // 60 (PUSHA), B8..BF (zero regs), 61 (POPA), F4 (HLT)
            // Place at 0xFFF1 so it also exercises TickFallback() in protected mode
            mbbsEmuMemoryCore.SetArray(1, 0xFFF1, new byte[]
            {
                0x60,
                0x31, 0xC0, // XOR AX, AX
                0x31, 0xC9, // XOR CX, CX
                0x31, 0xD2, // XOR DX, DX
                0x31, 0xDB, // XOR BX, BX
                0x61,
                0xF4
            });
            mbbsEmuCpuRegisters.IP = 0xFFF1;
            mbbsEmuCpuCore.Run();

            Assert.Equal(0x1111, mbbsEmuCpuRegisters.AX);
            Assert.Equal(0x2222, mbbsEmuCpuRegisters.CX);
            Assert.Equal(0x3333, mbbsEmuCpuRegisters.DX);
            Assert.Equal(0x4444, mbbsEmuCpuRegisters.BX);
            Assert.Equal(0x1000, mbbsEmuCpuRegisters.SP);
            Assert.Equal(0x5555, mbbsEmuCpuRegisters.BP);
            Assert.Equal(0x6666, mbbsEmuCpuRegisters.SI);
            Assert.Equal(0x7777, mbbsEmuCpuRegisters.DI);
        }
    }
}
