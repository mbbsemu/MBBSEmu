using FluentAssertions;
using Iced.Intel;
using MBBSEmu.Memory;
using System;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_DIV_Tests : Cpu32TestBase
    {
        private void Execute(Action<Assembler> build, bool useTick)
        {
            var asm = new Assembler(32);
            build(asm);
            asm.ret();
            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            if (useTick)
                while (!mbbsEmuCpuCore32.Registers.Halt) mbbsEmuCpuCore32.Tick();
            else
                mbbsEmuCpuCore32.Run();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Div32_QuotientOverflow_Faults(bool useTick)
        {
            Action run = () => Execute(a => { a.mov(edx, 1); a.mov(eax, 0); a.mov(ecx, 1); a.div(ecx); }, useTick);
            run.Should().Throw<DivideByZeroException>().WithMessage("*overflow*");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Idiv8_MinByMinusOne_Faults(bool useTick)
        {
            Action run = () => Execute(a => { a.mov(ax, 0x8000); a.mov(cl, 0xFF); a.idiv(cl); }, useTick);
            run.Should().Throw<DivideByZeroException>();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Idiv32_Int64MinByMinusOne_FaultsAsDivideError(bool useTick)
        {
            Action run = () => Execute(a => { a.mov(edx, 0x80000000); a.mov(eax, 0); a.mov(ecx, 0xFFFFFFFF); a.idiv(ecx); }, useTick);
            run.Should().Throw<DivideByZeroException>();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void DivAndIdiv_InRange_StillWork(bool useTick)
        {
            Execute(a =>
            {
                a.mov(edx, 0);
                a.mov(eax, 100);
                a.mov(ecx, 7);
                a.div(ecx);        // 14 r 2
                a.mov(ebx, eax);
                a.mov(esi, edx);
                a.mov(eax, unchecked((uint)-100));
                a.cdq();
                a.idiv(ecx);       // -14 r -2
            }, useTick);

            mbbsEmuCpuCore32.Registers.EBX.Should().Be(14u);
            mbbsEmuCpuCore32.Registers.ESI.Should().Be(2u);
            mbbsEmuCpuCore32.Registers.EAX.Should().Be(unchecked((uint)-14));
            mbbsEmuCpuCore32.Registers.EDX.Should().Be(unchecked((uint)-2));
        }
    }
}
