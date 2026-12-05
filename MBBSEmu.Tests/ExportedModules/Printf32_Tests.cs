using FluentAssertions;
using MBBSEmu.HostProcess.ExportedModules;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using System.Text;
using Xunit;

namespace MBBSEmu.Tests.ExportedModules
{
    /// <summary>
    ///     printf size modifiers for 32-bit (MSVC) modules: arguments are read from a flat cdecl va_list
    /// </summary>
    public class Printf32_Tests : TestBase
    {
        private const uint ArgsBase = 0x20001000;
        private const uint TargetBase = 0x20002000;
        private readonly Flat32MemoryCore _memory = new(new MessageLogger());

        public Printf32_Tests()
        {
            _memory.EnsureRange(0x20000000, 0x10000);
        }

        private string Format(string format, params uint[] dwords)
        {
            for (var i = 0; i < dwords.Length; i++)
                _memory.SetDWord32(ArgsBase + (uint)i * 4, dwords[i]);

            var reader = new PrintfArgumentReader(_memory, FarPtr.FromUInt32(ArgsBase), 0, is32Bit: true);
            var result = PrintfFormatter.Format(Encoding.ASCII.GetBytes(format), reader, _memory, page => _memory.HasPage(page));
            return Encoding.ASCII.GetString(result);
        }

        private uint String(uint address, string s)
        {
            _memory.SetBytes32(address, Encoding.ASCII.GetBytes(s + "\0"));
            return address;
        }

        [Fact]
        public void LongLong_ReadsEightBytes_AndLaterArgumentsStayAligned()
        {
            var str = String(0x20003000, "x");
            Format("%lld %s", 5, 0, str).Should().Be("5 x");
            Format("%I64d|%I64u|%llx", 0xFFFFFFFE, 0xFFFFFFFF, 0, 1, 0xDEADBEEF, 0x12).Should().Be("-2|4294967296|12deadbeef");
        }

        [Fact]
        public void LongLong_MinValue_PrintsWithoutOverflow()
        {
            Format("%lld", 0, 0x80000000).Should().Be("-9223372036854775808");
        }

        [Fact]
        public void I32_AndPlainI_AreThirtyTwoBit()
        {
            Format("%I32d %Iu", 0xFFFFFFFF, 7).Should().Be("-1 7");
        }

        [Fact]
        public void Hh_TruncatesToChar()
        {
            Format("%hhd %hhu", 0x1FF, 0x1FF).Should().Be("-1 255");
        }

        [Theory]
        [InlineData("abc%hn", 2)]
        [InlineData("abc%hhn", 1)]
        [InlineData("abc%n", 4)]
        [InlineData("abc%ln", 4)]
        [InlineData("abc%lln", 8)]
        public void PercentN_WritesOnlyTheTargetWidth(string format, int width)
        {
            _memory.FillBytes32(TargetBase, 16, 0xAA);

            Format(format, TargetBase).Should().Be("abc");

            var bytes = _memory.GetBytes32(TargetBase, 16).ToArray();
            bytes[0].Should().Be(3);
            for (var i = 1; i < width; i++)
                bytes[i].Should().Be(0, $"byte {i} is part of the {width}-byte target");
            for (var i = width; i < 16; i++)
                bytes[i].Should().Be(0xAA, $"byte {i} is past the {width}-byte target");
        }

        [Fact]
        public void PrecisionString_Crosses64KBPageBoundary()
        {
            _memory.EnsureRange(0x20000000, 0x20000);
            const uint addr = 0x2000FFFCu; // 4 bytes before 0x20010000
            _memory.SetBytes32(addr, Encoding.ASCII.GetBytes("ABCDEFGH\0"));

            Format("%.6s", addr).Should().Be("ABCDEF");
        }

        [Fact]
        public void C99Modifiers_Z_T_J_And_UppercaseF()
        {
            Format("%zu %td %jd", 42u, 0xFFFFFFFEu, 0x00000001u, 0x00000001u).Should().Be("42 -2 4294967297");

            var bits = System.BitConverter.DoubleToUInt64Bits(1.5);
            Format("%.2F", (uint)bits, (uint)(bits >> 32)).Should().Be("1.50");
        }
    }
}
