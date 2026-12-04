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
            for (var i = 0x04; i < 0x18; i++)
                user32.Data[i] = (byte)i; //keys
            for (var i = 0x51; i < User32.Size; i++)
                user32.Data[i] = 0xAB;

            var user = new User { State = 7, Substt = 3, UserClass = 2 };
            user32.CopyFrom(user);

            user32.State.Should().Be(7);
            user32.Substt.Should().Be(3);
            user32.UserClass.Should().Be(2);
            for (var i = 0x04; i < 0x18; i++)
                user32.Data[i].Should().Be((byte)i);
            for (var i = 0x51; i < User32.Size; i++)
                user32.Data[i].Should().Be(0xAB);
        }
    }
}
