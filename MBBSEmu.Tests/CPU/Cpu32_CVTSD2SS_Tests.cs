using FluentAssertions;
using Iced.Intel;
using MBBSEmu.Memory;
using System;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    /// <summary>
    ///     CVTSD2SS / CVTSI2SS narrow to float with the MXCSR rounding control
    /// </summary>
    public class Cpu32_CVTSD2SS_Tests : Cpu32TestBase
    {
        private float Convert(uint roundingControl, Action<Assembler> load)
        {
            mbbsEmuFlatMemoryCore.SetDWord32(DataBase + 0x100, 0x1F80u | (roundingControl << 13));
            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.ldmxcsr(__dword_ptr[eax + 0x100]);
            load(asm);
            asm.movd(edx, xmm0);
            asm.ret();
            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            mbbsEmuCpuCore32.Run();
            return BitConverter.UInt32BitsToSingle(mbbsEmuCpuCore32.Registers.EDX);
        }

        private float FromInt(uint rc, int value) => Convert(rc, a => { a.mov(ecx, (uint)value); a.cvtsi2ss(xmm0, ecx); });

        private float FromDouble(uint rc, double value)
        {
            mbbsEmuFlatMemoryCore.SetQWord32(DataBase, BitConverter.DoubleToUInt64Bits(value));
            return Convert(rc, a => a.cvtsd2ss(xmm0, __qword_ptr[eax]));
        }

        [Theory]
        [InlineData(0u, 16777216f)] // nearest-even (16777217 is a tie)
        [InlineData(1u, 16777216f)] // down
        [InlineData(2u, 16777218f)] // up
        [InlineData(3u, 16777216f)] // toward zero
        public void Cvtsi2ss_RespectsRoundingControl(uint rc, float expected)
        {
            FromInt(rc, 16777217).Should().Be(expected);
        }

        [Fact]
        public void Cvtsi2ss_NegativeTowardZero()
        {
            FromInt(3u, -16777217).Should().Be(-16777216f);
            FromInt(1u, -16777217).Should().Be(-16777218f);
        }

        [Fact]
        public void Cvtsd2ss_DirectedRoundingBracketsTheExactValue()
        {
            var down = FromDouble(1u, 0.1);
            var up = FromDouble(2u, 0.1);
            ((double)down).Should().BeLessThan(0.1);
            ((double)up).Should().BeGreaterThan(0.1);
            MathF.BitIncrement(down).Should().Be(up);
            FromDouble(3u, 0.1).Should().Be(down);
            FromDouble(0u, 0.1).Should().Be((float)0.1);
        }

        [Fact]
        public void Cvtsd2ss_ExactValues_AreUnchanged()
        {
            FromDouble(2u, 0.5).Should().Be(0.5f);
            FromDouble(3u, -3.0).Should().Be(-3f);
        }
    }
}
