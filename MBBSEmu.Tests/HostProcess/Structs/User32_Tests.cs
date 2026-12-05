using FluentAssertions;
using MBBSEmu.HostProcess.Structs;
using Xunit;

namespace MBBSEmu.Tests.Structs
{
    public class User32_Tests
    {
        [Fact]
        public void CopyFrom_UpdatesMappedFields_PreservesUnmappedBytes()
        {
            var user32 = new User32();
            for (var i = 0x14; i < 0x18; i++)
                user32.Data[i] = (byte)i; // keys pointer (+0x14..+0x17)
            for (var i = 0x55; i < User32.Size; i++)
                user32.Data[i] = 0xAB; // tail padding after lcstat (+0x54)

            var user = new User { State = 7, Substt = 3, UserClass = 2 };
            user32.CopyFrom(user);

            user32.State.Should().Be(7);
            user32.Substt.Should().Be(3);
            user32.UserClass.Should().Be(2);
            for (var i = 0x14; i < 0x18; i++)
                user32.Data[i].Should().Be((byte)i);
            for (var i = 0x55; i < User32.Size; i++)
                user32.Data[i].Should().Be(0xAB);
        }

        [Fact]
        public void CopyFrom_PreservesTspxtHighByte_And_SessionBaudChanges()
        {
            var user32 = new User32 { Tspxt = 0x1234, Baud = 115200 };
            var user = new User { Baud = 9600 };
            var ext = new ExtUser();
            System.BitConverter.GetBytes(115200).CopyTo(ext.Data, 5); // baud
            ext.Data[9] = 0x34; // tspxt

            user32.CopyFrom(user, ext);

            user32.Tspxt.Should().Be(0x1234, "high byte of Tspxt must be preserved when low byte is unchanged");
            user32.Baud.Should().Be(9600u, "stale ext.baud must not overwrite a newer session change to u.Baud");

            // When u.Baud matches clamped ext.baud (65535 for 115200), ext.baud promotes cleanly
            user.Baud = ushort.MaxValue;
            user32.CopyFrom(user, ext);
            user32.Baud.Should().Be(115200u);
        }
    }
}
