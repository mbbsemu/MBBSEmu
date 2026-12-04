using FluentAssertions;
using Iced.Intel;
using System;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    /// <summary>
    ///     x87 arithmetic with integer memory operands (FIADD/FISUB/FISUBR/FIMUL/FIDIV/FIDIVR, FICOM/FICOMP),
    ///     through both Run (fast path) and Tick
    /// </summary>
    public class Cpu32_FIADD_Tests : Cpu32TestBase
    {
        private double RunOp(Action<Assembler, AssemblerMemoryOperand> op, bool m16, bool useTick)
        {
            mbbsEmuFlatMemoryCore.SetQWord32(DataBase, BitConverter.DoubleToUInt64Bits(10.0));
            if (m16) mbbsEmuFlatMemoryCore.SetWord32(DataBase + 8, unchecked((ushort)-4));
            else mbbsEmuFlatMemoryCore.SetDWord32(DataBase + 8, unchecked((uint)-4));

            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.fld(__qword_ptr[eax]);
            op(asm, m16 ? __word_ptr[eax + 8] : __dword_ptr[eax + 8]);
            asm.fstp(__qword_ptr[eax + 16]);
            asm.ret();

            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(MBBSEmu.Memory.Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            if (useTick)
                while (!mbbsEmuCpuCore32.Registers.Halt) mbbsEmuCpuCore32.Tick();
            else
                mbbsEmuCpuCore32.Run();

            return BitConverter.UInt64BitsToDouble(mbbsEmuFlatMemoryCore.GetQWord32(DataBase + 16));
        }

        [Theory]
        [InlineData(0, 6.0)]    // 10 + -4
        [InlineData(1, 14.0)]   // 10 - -4
        [InlineData(2, -14.0)]  // -4 - 10
        [InlineData(3, -40.0)]  // 10 * -4
        [InlineData(4, -2.5)]   // 10 / -4
        [InlineData(5, -0.4)]   // -4 / 10
        public void IntegerOperandArithmetic(int kind, double expected)
        {
            Action<Assembler, AssemblerMemoryOperand> op = kind switch
            {
                0 => (a, m) => a.fiadd(m),
                1 => (a, m) => a.fisub(m),
                2 => (a, m) => a.fisubr(m),
                3 => (a, m) => a.fimul(m),
                4 => (a, m) => a.fidiv(m),
                _ => (a, m) => a.fidivr(m)
            };

            foreach (var m16 in new[] { false, true })
            foreach (var useTick in new[] { false, true })
                RunOp(op, m16, useTick).Should().Be(expected, $"m16={m16} tick={useTick}");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Ficomp_SetsConditionCodesAndPops(bool useTick)
        {
            mbbsEmuFlatMemoryCore.SetDWord32(DataBase, 3);
            mbbsEmuFlatMemoryCore.SetDWord32(DataBase + 4, 5);

            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.fild(__dword_ptr[eax]);      // ST0 = 3
            asm.ficomp(__dword_ptr[eax + 4]); // 3 < 5 -> C0 = 1, pop
            asm.fnstsw(ax);
            asm.ret();

            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(MBBSEmu.Memory.Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            if (useTick)
                while (!mbbsEmuCpuCore32.Registers.Halt) mbbsEmuCpuCore32.Tick();
            else
                mbbsEmuCpuCore32.Run();

            var sw = mbbsEmuCpuCore32.Registers.AX;
            (sw & 0x0100).Should().NotBe(0, "C0 set for ST0 < operand");
            (sw & 0x4000).Should().Be(0, "C3 clear when not equal");
            ((sw >> 11) & 7).Should().Be(mbbsEmuCpuCore32.Registers.Fpu.GetStackTop(), "FNSTSW reports TOP");
        }
    }
}
