using FluentAssertions;
using Iced.Intel;
using MBBSEmu.Memory;
using System;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    /// <summary>
    ///     SSE2 integer instructions advertised through CPUID: shuffles, unpacks, packed arithmetic, shifts, scalar compares
    /// </summary>
    public class Cpu32_SSE2Integer_Tests : Cpu32TestBase
    {
        private const uint A = DataBase;        // xmm0 source
        private const uint B = DataBase + 0x10; // xmm1 source
        private const uint R = DataBase + 0x20; // result

        private byte[] Run(Action<Assembler> op, byte[] a, byte[] b = null)
        {
            mbbsEmuFlatMemoryCore.SetBytes32(A, a);
            mbbsEmuFlatMemoryCore.SetBytes32(B, b ?? new byte[16]);
            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.movdqu(xmm0, __[eax]);
            asm.movdqu(xmm1, __[eax + 0x10]);
            op(asm);
            asm.movdqu(__[eax + 0x20], xmm0);
            asm.ret();
            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            mbbsEmuCpuCore32.Run();
            return mbbsEmuFlatMemoryCore.GetBytes32(R, 16).ToArray();
        }

        private static byte[] Seq(int start) { var r = new byte[16]; for (var i = 0; i < 16; i++) r[i] = (byte)(start + i); return r; }
        private static byte[] Dwords(params uint[] d) { var r = new byte[16]; for (var i = 0; i < 4; i++) BitConverter.GetBytes(d[i]).CopyTo(r, i * 4); return r; }
        private static uint Dword(byte[] b, int i) => BitConverter.ToUInt32(b, i * 4);

        [Fact]
        public void Pshufd_ReordersDwords()
        {
            var r = Run(a => a.pshufd(xmm0, xmm0, 0b00_01_10_11), Dwords(10, 11, 12, 13));
            new[] { Dword(r, 0), Dword(r, 1), Dword(r, 2), Dword(r, 3) }.Should().Equal(13u, 12u, 11u, 10u);

            r = Run(a => a.pshufd(xmm0, xmm0, 0), Dwords(7, 8, 9, 10)); // broadcast, as SSE2 memset does
            new[] { Dword(r, 0), Dword(r, 1), Dword(r, 2), Dword(r, 3) }.Should().Equal(7u, 7u, 7u, 7u);
        }

        [Fact]
        public void Punpcklbw_And_Punpckhdq_Interleave()
        {
            var r = Run(a => a.punpcklbw(xmm0, xmm1), Seq(0), Seq(0x80));
            r.Should().Equal(0x00, 0x80, 0x01, 0x81, 0x02, 0x82, 0x03, 0x83, 0x04, 0x84, 0x05, 0x85, 0x06, 0x86, 0x07, 0x87);

            r = Run(a => a.punpckhdq(xmm0, xmm1), Dwords(0, 1, 2, 3), Dwords(10, 11, 12, 13));
            new[] { Dword(r, 0), Dword(r, 1), Dword(r, 2), Dword(r, 3) }.Should().Equal(2u, 12u, 3u, 13u);
        }

        [Fact]
        public void PackedAddSub_WrapPerLane()
        {
            var r = Run(a => a.paddb(xmm0, xmm1), Seq(0xF8), Seq(0x10));
            r[0].Should().Be(0x08); // 0xF8 + 0x10 wraps
            r = Run(a => a.psubd(xmm0, xmm1), Dwords(0, 5, 100, 1), Dwords(1, 2, 50, 1));
            new[] { Dword(r, 0), Dword(r, 1), Dword(r, 2), Dword(r, 3) }.Should().Equal(0xFFFFFFFFu, 3u, 50u, 0u);
        }

        [Fact]
        public void PminubPmaxub_AreUnsigned()
        {
            var a = new byte[16]; a[0] = 0x80; a[1] = 0x05;
            var b = new byte[16]; b[0] = 0x7F; b[1] = 0x09;
            Run(x => x.pminub(xmm0, xmm1), a, b)[..2].Should().Equal(0x7F, 0x05);
            Run(x => x.pmaxub(xmm0, xmm1), a, b)[..2].Should().Equal(0x80, 0x09);
        }

        [Fact]
        public void BitShifts_ImmediateAndOutOfRange()
        {
            var r = Run(a => a.psrlw(xmm0, 4), Dwords(0x8000F000, 0, 0, 0));
            Dword(r, 0).Should().Be(0x08000F00u);
            r = Run(a => a.psraw(xmm0, 4), Dwords(0x8000F000, 0, 0, 0));
            Dword(r, 0).Should().Be(0xF800FF00u);
            r = Run(a => a.pslld(xmm0, 40), Dwords(1, 2, 3, 4)); // count >= width clears
            new[] { Dword(r, 0), Dword(r, 3) }.Should().Equal(0u, 0u);
            r = Run(a => a.psrad(xmm0, 40), Dwords(0x80000000, 1, 0, 0)); // fills with the sign bit
            new[] { Dword(r, 0), Dword(r, 1) }.Should().Equal(0xFFFFFFFFu, 0u);
        }

        [Fact]
        public void ByteShifts_MoveWholeRegister()
        {
            var r = Run(a => a.psrldq(xmm0, 4), Seq(0));
            r[0].Should().Be(4);
            r[12..].Should().Equal(0, 0, 0, 0);
            r = Run(a => a.pslldq(xmm0, 16), Seq(1));
            r.Should().OnlyContain(x => x == 0);
        }

        [Theory]
        [InlineData(0, 1.0, 1.0, true)]          // EQ
        [InlineData(1, 1.0, 2.0, true)]          // LT
        [InlineData(1, 2.0, 1.0, false)]
        [InlineData(3, double.NaN, 1.0, true)]   // UNORD
        [InlineData(4, double.NaN, 1.0, true)]   // NEQ is true for NaN
        [InlineData(7, 1.0, 2.0, true)]          // ORD
        public void Cmpsd_SetsAllOnesWhenThePredicateHolds(byte predicate, double a, double b, bool expected)
        {
            var r = Run(x => x.cmpsd(xmm0, xmm1, predicate),
                BitConverter.GetBytes(a).Concat8(0x1122334455667788),
                BitConverter.GetBytes(b).Concat8(0));
            BitConverter.ToUInt64(r, 0).Should().Be(expected ? ulong.MaxValue : 0UL);
            BitConverter.ToUInt64(r, 8).Should().Be(0x1122334455667788UL, "the high lane is unchanged");
        }

        [Fact]
        public void Cpuid_AdvertisesSse2ButNotFxsr()
        {
            var asm = new Assembler(32);
            asm.mov(eax, 1);
            asm.cpuid();
            asm.ret();
            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            mbbsEmuCpuCore32.Run();

            var edx = mbbsEmuCpuCore32.Registers.EDX;
            (edx & (1u << 25)).Should().NotBe(0u, "SSE");
            (edx & (1u << 26)).Should().NotBe(0u, "SSE2");
            (edx & (1u << 24)).Should().Be(0u, "FXSAVE/FXRSTOR aren't implemented");
            (edx & (1u << 23)).Should().Be(0u, "no MMX");
            (edx & (1u << 4)).Should().NotBe(0u, "TSC: RDTSC works and IsProcessorFeaturePresent(8) reports it");
        }

        [Fact]
        public void Cmpss_OnlyTouchesTheLowDword()
        {
            var a = new byte[16]; BitConverter.GetBytes(1.0f).CopyTo(a, 0); BitConverter.GetBytes(0xAABBCCDDu).CopyTo(a, 4);
            var b = new byte[16]; BitConverter.GetBytes(1.0f).CopyTo(b, 0);
            var r = Run(x => x.cmpss(xmm0, xmm1, 0), a, b);
            Dword(r, 0).Should().Be(0xFFFFFFFFu);
            Dword(r, 1).Should().Be(0xAABBCCDDu);
        }
    }

    internal static class ByteArrayTestExtensions
    {
        public static byte[] Concat8(this byte[] low, ulong high)
        {
            var r = new byte[16];
            low.CopyTo(r, 0);
            BitConverter.GetBytes(high).CopyTo(r, 8);
            return r;
        }
    }
}
