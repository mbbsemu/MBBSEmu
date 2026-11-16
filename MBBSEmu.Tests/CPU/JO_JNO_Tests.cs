using Xunit;

namespace MBBSEmu.Tests.CPU
{
    public class JO_JNO_Tests : CpuTestBase
    {
        [Theory]
        [InlineData((ushort)0x0000, true, (ushort)0x0010)]
        [InlineData((ushort)0x0000, false, (ushort)0x0003)]
        [InlineData((ushort)0xFFF2, true, (ushort)0x0010)]
        [InlineData((ushort)0xFFF2, false, (ushort)0xFFF5)]
        public void Jo_ShortAndNear_WorkInFastAndFallbackPaths(ushort startIp, bool overflowFlag, ushort expectedHaltIpPlusOne)
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            mbbsEmuCpuRegisters.CS = 1;
            mbbsEmuCpuRegisters.OverflowFlag = overflowFlag;
            mbbsEmuCpuRegisters.IP = startIp;

            // 70 rel8 (JO short to 0x000F) or fall through to HLT at startIp + 2
            sbyte rel8 = (sbyte)(0x000F - (short)(startIp + 2));
            mbbsEmuMemoryCore.SetArray(1, startIp, new byte[] { 0x70, (byte)rel8, 0xF4 });
            mbbsEmuMemoryCore.SetByte(1, 0x000F, 0xF4);

            mbbsEmuCpuCore.Run();
            Assert.Equal(expectedHaltIpPlusOne, mbbsEmuCpuRegisters.IP);
        }

        [Theory]
        [InlineData((ushort)0x0000, false, (ushort)0x0010)]
        [InlineData((ushort)0x0000, true, (ushort)0x0005)]
        [InlineData((ushort)0xFFF2, false, (ushort)0x0010)]
        [InlineData((ushort)0xFFF2, true, (ushort)0xFFF7)]
        public void Jno_Near16_WorksInFastAndFallbackPaths(ushort startIp, bool overflowFlag, ushort expectedHaltIpPlusOne)
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            mbbsEmuCpuRegisters.CS = 1;
            mbbsEmuCpuRegisters.OverflowFlag = overflowFlag;
            mbbsEmuCpuRegisters.IP = startIp;

            // 0F 81 rel16 (JNO near to 0x000F) or fall through to HLT at startIp + 4
            ushort rel16 = (ushort)(0x000F - (startIp + 4));
            mbbsEmuMemoryCore.SetArray(1, startIp, new byte[] { 0x0F, 0x81, (byte)rel16, (byte)(rel16 >> 8), 0xF4 });
            mbbsEmuMemoryCore.SetByte(1, 0x000F, 0xF4);

            mbbsEmuCpuCore.Run();
            Assert.Equal(expectedHaltIpPlusOne, mbbsEmuCpuRegisters.IP);
        }
    }
}
