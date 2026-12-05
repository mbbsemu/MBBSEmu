using FluentAssertions;
using MBBSEmu.CPU;
using Xunit;

namespace MBBSEmu.Tests.CPU
{
    /// <summary>
    ///     The EFLAGS ID bit (CPUID detection) is only modifiable on the 32-bit core, which implements CPUID
    /// </summary>
    public class EFlags_Tests
    {
        private const uint IdBit = 0x00200000;

        [Fact]
        public void SharedSetEF_KeepsIdBitFixed_ForThe16BitCore()
        {
            var regs = CpuRegistersStruct.Create();
            regs.SetEF(IdBit | 0x1);
            (regs.EF() & IdBit).Should().Be(0u, "the 16-bit core has no CPUID, so detection must fail");
            regs.CarryFlag.Should().BeTrue();
        }

        [Fact]
        public void SetEF32_KeepsIdAndAcBits_ForThe32BitCore()
        {
            var regs = CpuRegistersStruct.Create();
            regs.SetEF32(IdBit | 0x00040000 | 0x1);
            regs.EF32().Should().Be(IdBit | 0x00040000 | 0x1);
            (regs.EF() & IdBit).Should().Be(0u);
        }
    }
}
