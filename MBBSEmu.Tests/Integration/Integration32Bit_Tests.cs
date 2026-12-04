using Xunit;

namespace MBBSEmu.Tests.Integration
{
    /// <summary>
    ///     Runs the entire MBBSEMU integration test suite identically against the 32-bit PE32 build
    ///     (MBBSEMU32.DLL), verifying 100% behavioral parity with the 16-bit NE build (MBBSEMU.DLL).
    /// </summary>
    [Collection("Non-Parallel")]
    public class Echo_32Bit_Tests : Echo_Tests
    {
        protected override bool Use32BitModule => true;
    }

    [Collection("Non-Parallel")]
    public class BtrievePrint_32Bit_Tests : BtrievePrint_Tests
    {
        protected override bool Use32BitModule => true;
    }

    [Collection("Non-Parallel")]
    public class FullScreenGlyphPassthrough_32Bit_Tests : FullScreenGlyphPassthrough_Tests
    {
        protected override bool Use32BitModule => true;
    }

    [Collection("Non-Parallel")]
    public class FullScreenWordWrap_32Bit_Tests : FullScreenWordWrap_Tests
    {
        protected override bool Use32BitModule => true;
    }

    [Collection("Non-Parallel")]
    public class ModuleUserState_32Bit_Tests : ModuleUserState_Tests
    {
        protected override bool Use32BitModule => true;
    }

    [Collection("Non-Parallel")]
    public class NightlyCleanup_32Bit_Tests : NightlyCleanup_Tests
    {
        protected override bool Use32BitModule => true;
    }

    [Collection("Non-Parallel")]
    public class RuntimeModuleLoad_32Bit_Tests : RuntimeModuleLoad_Tests
    {
        protected override bool Use32BitModule => true;
    }

    [Collection("Non-Parallel")]
    public class ScreenPause_32Bit_Tests : ScreenPause_Tests
    {
        protected override bool Use32BitModule => true;
    }

    [Collection("Non-Parallel")]
    public class TestSessionRawBytes_32Bit_Tests : TestSessionRawBytes_Tests
    {
        protected override bool Use32BitModule => true;
    }

    [Collection("Non-Parallel")]
    public class TextVariableService_32Bit_Tests : TextVariableService_Tests
    {
        protected override bool Use32BitModule => true;
    }
}
