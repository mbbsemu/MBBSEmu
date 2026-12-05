using FluentAssertions;
using MBBSEmu.HostProcess.ExportedModules;
using Xunit;

namespace MBBSEmu.Tests.ExportedModules
{
    public class GetParameterSize_Tests
    {
        [Theory]
        [InlineData(0u, true, (ushort)0)]
        [InlineData(0xFFFFu, true, (ushort)0xFFFF)]
        [InlineData(0xFFFFFFFFu, true, (ushort)0xFFFF)]   // -1
        [InlineData(0xFFFF8000u, true, (ushort)0x8000)]   // -32768
        [InlineData(0x10000u, false, (ushort)0)]
        [InlineData(70000u, false, (ushort)4464)]
        [InlineData(0x10100u, false, (ushort)0x100)]
        [InlineData(0xFFFF7FFFu, false, (ushort)0x7FFF)]  // -32769
        public void TryNarrowSize_RejectsValuesThatDontFit16Bits(uint value, bool fits, ushort low)
        {
            ExportedModuleBase.TryNarrowSize(value, out var size).Should().Be(fits);
            size.Should().Be(low);
        }
    }
}
