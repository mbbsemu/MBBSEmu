using FluentAssertions;
using Iced.Intel;
using System;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class MOVSB_Tests : CpuTestBase
    {
        [Fact]
        public void MOVSB_Test()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(2);
            mbbsEmuProtectedModeMemoryCore.AddSegment(3);
            mbbsEmuCpuRegisters.DS = 2;
            mbbsEmuCpuRegisters.SI = 0;
            mbbsEmuCpuRegisters.ES = 3;
            mbbsEmuCpuRegisters.DI = 0;
            mbbsEmuMemoryCore.SetByte(mbbsEmuCpuRegisters.DS, mbbsEmuCpuRegisters.SI, 0xFF);
            mbbsEmuMemoryCore.SetByte(mbbsEmuCpuRegisters.ES, mbbsEmuCpuRegisters.DI, 0x0);

            var instructions = new Assembler(16);

            instructions.movsb();
            CreateCodeSegment(instructions);

            mbbsEmuCpuCore.Tick();

            Assert.Equal(0xFF, mbbsEmuMemoryCore.GetByte(mbbsEmuCpuRegisters.ES, 0));
            Assert.Equal(1, mbbsEmuCpuRegisters.SI);
            Assert.Equal(1, mbbsEmuCpuRegisters.DI);
        }

        [Fact]
        public void MOVSB_Rep_Test()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(2);
            mbbsEmuProtectedModeMemoryCore.AddSegment(3);
            mbbsEmuCpuRegisters.DS = 2;
            mbbsEmuCpuRegisters.SI = 0;
            mbbsEmuCpuRegisters.ES = 3;
            mbbsEmuCpuRegisters.DI = 0;
            mbbsEmuCpuRegisters.CX = 10;
            mbbsEmuMemoryCore.FillArray(mbbsEmuCpuRegisters.DS, 0, 0xFF, 0xFF);
            mbbsEmuMemoryCore.FillArray(mbbsEmuCpuRegisters.ES, 0, 0xFF, 0x0);

            var instructions = new Assembler(16);

            instructions.rep.movsb();
            CreateCodeSegment(instructions);

            mbbsEmuCpuCore.Tick();

            //Verify the 10 bytes were copies
            for (ushort i = 0; i < 10; i++)
                Assert.Equal(0xFF, mbbsEmuMemoryCore.GetByte(mbbsEmuCpuRegisters.ES, i));

            Assert.Equal(0, mbbsEmuMemoryCore.GetByte(mbbsEmuCpuRegisters.ES, 11));

            Assert.Equal(0, mbbsEmuCpuRegisters.CX);
            Assert.Equal(10, mbbsEmuCpuRegisters.SI);
            Assert.Equal(10, mbbsEmuCpuRegisters.DI);
        }

        [Fact]
        public void MOVSB_Rep_DF_Test()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(2);
            mbbsEmuProtectedModeMemoryCore.AddSegment(3);
            mbbsEmuCpuRegisters.DS = 2;
            mbbsEmuCpuRegisters.SI = 11;
            mbbsEmuCpuRegisters.ES = 3;
            mbbsEmuCpuRegisters.DI = 11;
            mbbsEmuCpuRegisters.CX = 10;
            mbbsEmuCpuRegisters.DirectionFlag = true;

            mbbsEmuMemoryCore.FillArray(mbbsEmuCpuRegisters.DS, 0, 0xFF, 0xFF);
            mbbsEmuMemoryCore.FillArray(mbbsEmuCpuRegisters.ES, 0, 0xFF, 0x0);

            var instructions = new Assembler(16);

            instructions.rep.movsb();
            CreateCodeSegment(instructions);

            mbbsEmuCpuCore.Tick();

            //Verify the 10 Words were copies
            for (ushort i = 11; i > 1; i--)
                Assert.Equal(0xFF, mbbsEmuMemoryCore.GetByte(mbbsEmuCpuRegisters.ES, i));

            Assert.Equal(0, mbbsEmuMemoryCore.GetByte(mbbsEmuCpuRegisters.ES, 0));

            Assert.Equal(0, mbbsEmuCpuRegisters.CX);
            Assert.Equal(1, mbbsEmuCpuRegisters.SI);
            Assert.Equal(1, mbbsEmuCpuRegisters.DI);
        }

        private static byte[] FilledArray(int size, byte value)
        {
            var ret = new byte[size];
            Array.Fill(ret, value);
            return ret;
        }

        [Fact]
        public void memcpy()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(0);
            mbbsEmuProtectedModeMemoryCore.AddSegment(2);
            mbbsEmuCpuRegisters.DS = mbbsEmuCpuRegisters.ES = 2;
            mbbsEmuCpuRegisters.SS = 0;
            mbbsEmuCpuRegisters.SP = 0x100;

            // fill first half with 0xFF
            mbbsEmuMemoryCore.FillArray(mbbsEmuCpuRegisters.DS, offset: 0, count: 0x7FFF, value: 0xFF);
            // second half with 0x00
            mbbsEmuMemoryCore.FillArray(mbbsEmuCpuRegisters.ES, offset: 0x8000, count: 0x7FFF, value: 0x0);

            mbbsEmuMemoryCore.GetArray(new MBBSEmu.Memory.FarPtr(2, 0x10), 255).ToArray().Should().BeEquivalentTo(FilledArray(255, 0xFF));
            mbbsEmuMemoryCore.GetArray(new MBBSEmu.Memory.FarPtr(2, 0x9000), 255).ToArray().Should().BeEquivalentTo(FilledArray(255, 0));

            var instructions = new Assembler(16);
            var memcpy = instructions.CreateLabel();
            var evenLength = instructions.CreateLabel();

            instructions.push(0x00FF); // length, copy 255 bytes
            instructions.push(0x9000); // src, will be 0s
            instructions.push(0x0010); // dst, will be 0xFF
            instructions.call(memcpy);
            instructions.hlt();

            /*
            dst             = word ptr  4
            src             = word ptr  6
            length          = word ptr  8
            */
            instructions.Label(ref memcpy);
            instructions.push(bp);
            instructions.mov(bp, sp);
            instructions.push(si);
            instructions.push(di);
            instructions.push(ds);
            instructions.pop(es);
            instructions.mov(di, __word_ptr[bp + 4]); // dst
            instructions.mov(si, __word_ptr[bp + 6]); // src
            instructions.mov(cx, __word_ptr[bp + 8]); // length
            instructions.shr(cx, 1);
            instructions.cld();
            instructions.rep.movsw();
            instructions.jae(evenLength); // jnb
            instructions.movsb();
            instructions.Label(ref evenLength);
            instructions.mov(ax, __word_ptr[bp + 4]); // dst, return value
            instructions.pop(di);
            instructions.pop(si);
            instructions.pop(bp);
            instructions.ret();
            CreateCodeSegment(instructions);

            while (!mbbsEmuCpuRegisters.Halt)
                mbbsEmuCpuCore.Tick();

            mbbsEmuCpuRegisters.CX.Should().Be(0);
            // assert dst had 0 copied for 255 bytes
            mbbsEmuMemoryCore.GetArray(new MBBSEmu.Memory.FarPtr(2, 0x10), 255).ToArray().Should().BeEquivalentTo(FilledArray(255, 0));
            // assert dst + 256 is still 0xFF
            mbbsEmuMemoryCore.GetByte(new MBBSEmu.Memory.FarPtr(2, 0x10 + 256)).Should().Be(0xFF);
            // assert no change in source data
            mbbsEmuMemoryCore.GetArray(new MBBSEmu.Memory.FarPtr(2, 0x9000), 255).ToArray().Should().BeEquivalentTo(FilledArray(255, 0));
        }

        [Fact]
        public void RepMovsb_And_RepMovsw_ForwardNonOverlapping_And_Overlapping()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(2);
            mbbsEmuCpuRegisters.DS = 2;
            mbbsEmuCpuRegisters.ES = 2;

            // 1. Forward non-overlapping REP MOVSB (bulk-copy path)
            for (ushort i = 0; i < 64; i++)
                mbbsEmuMemoryCore.SetByte(2, i, (byte)(i + 1));

            mbbsEmuCpuRegisters.SI = 0;
            mbbsEmuCpuRegisters.DI = 0x100;
            mbbsEmuCpuRegisters.CX = 64;
            mbbsEmuCpuRegisters.DirectionFlag = false;

            var instructions = new Assembler(16);
            instructions.rep.movsb();
            // 2. Forward overlapping REP MOVSB (DI = SI + 1, scalar propagation path)
            instructions.mov(si, 0x200);
            instructions.mov(di, 0x201);
            instructions.mov(cx, 15);
            instructions.rep.movsb();
            // 3. Forward overlapping REP MOVSW (DI = SI + 2, scalar propagation path)
            instructions.mov(si, 0x300);
            instructions.mov(di, 0x302);
            instructions.mov(cx, 7);
            instructions.rep.movsw();
            instructions.hlt();
            CreateCodeSegment(instructions);

            mbbsEmuMemoryCore.SetByte(2, 0x200, 0x5A);
            mbbsEmuMemoryCore.SetWord(2, 0x300, 0xCAFE);

            mbbsEmuCpuCore.Run();

            for (ushort i = 0; i < 64; i++)
                Assert.Equal((byte)(i + 1), mbbsEmuMemoryCore.GetByte(2, (ushort)(0x100 + i)));

            for (ushort i = 0; i < 16; i++)
                Assert.Equal(0x5A, mbbsEmuMemoryCore.GetByte(2, (ushort)(0x200 + i)));

            for (ushort i = 0; i < 8; i++)
                Assert.Equal(0xCAFE, mbbsEmuMemoryCore.GetWord(2, (ushort)(0x300 + i * 2)));
        }

        [Fact]
        public void Movsb_Movsw_HonorSegmentOverride_And_SelfOverlap_InFallbackPath()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            mbbsEmuProtectedModeMemoryCore.AddSegment(2);
            mbbsEmuProtectedModeMemoryCore.AddSegment(3);
            mbbsEmuCpuRegisters.CS = 1;
            mbbsEmuCpuRegisters.DS = 2;
            mbbsEmuCpuRegisters.ES = 3;
            mbbsEmuCpuRegisters.DirectionFlag = false;

            // Put 0x42 at ES:[0] (segment 3) and 0x99 at DS:[0] (segment 2)
            mbbsEmuMemoryCore.SetByte(3, 0, 0x42);
            mbbsEmuMemoryCore.SetByte(2, 0, 0x99);

            // Place ES: REP MOVSB (26 F3 A4) at 0xFFF2 so it executes via TickFallback()
            // With SI = 0, DI = 1, CX = 4 in segment 3 (self-overlapping RLE fill of 0x42 across bytes 1..4)
            mbbsEmuCpuRegisters.SI = 0;
            mbbsEmuCpuRegisters.DI = 1;
            mbbsEmuCpuRegisters.CX = 4;
            mbbsEmuCpuRegisters.IP = 0xFFF2;
            mbbsEmuMemoryCore.SetArray(1, 0xFFF2, new byte[] { 0x26, 0xF3, 0xA4, 0xF4 });
            mbbsEmuCpuCore.Run();

            for (ushort i = 0; i < 5; i++)
                Assert.Equal(0x42, mbbsEmuMemoryCore.GetByte(3, i));
        }
    }
}
