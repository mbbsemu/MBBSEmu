using FluentAssertions;
using MBBSEmu.HostProcess.Structs;
using System;
using Xunit;

namespace MBBSEmu.Tests.Structs
{
    public class Struct32Layout_Tests
    {
        [Fact]
        public void BtvFile32_LastknIsInt_KeyLengthsFollowAt148()
        {
            var bb = new BtvFileStruct(true);
            bb.lastkn = 3;
            bb.SetKeyLength(0, 10);
            bb.SetKeyLength(23, 77);

            BitConverter.ToInt32(bb.Data, 144).Should().Be(3);
            BitConverter.ToUInt16(bb.Data, 148).Should().Be(10);
            BitConverter.ToUInt16(bb.Data, 148 + 23 * 2).Should().Be(77);
            (148 + 24 * 2).Should().Be(BtvFileStruct.Size32);
        }

        [Fact]
        public void BtvFile16_LayoutUnchanged()
        {
            var bb = new BtvFileStruct(false);
            bb.lastkn = 3;
            bb.SetKeyLength(0, 10);
            BitConverter.ToUInt16(bb.Data, 142).Should().Be(3);
            BitConverter.ToUInt16(bb.Data, 144).Should().Be(10);
        }

        [Fact]
        public void User32_BaudAbove16Bits_SurvivesARoundTripThroughTheSession()
        {
            var user32 = new User32 { Baud = 115200 };
            var user = new User();

            user32.CopyTo(user);
            user.Baud.Should().Be(ushort.MaxValue, "the 16-bit record saturates");
            user32.CopyFrom(user);
            user32.Baud.Should().Be(115200u);

            user.Baud = 2400; // the session changed it
            user32.CopyFrom(user);
            user32.Baud.Should().Be(2400u);
        }
    }
}
