using FluentAssertions;
using MBBSEmu.Memory;
using MBBSEmu.Module;
using System;
using Xunit;

namespace MBBSEmu.Tests.Module
{
    public class Execute32StackTop_Tests
    {
        [Fact]
        public void OutermostCall_UsesStackTop()
        {
            MbbsModule.GetExecute32StackTop(null, 0).Should().Be(Flat32MemoryCore.STACK_TOP);
        }

        [Fact]
        public void NestedCall_StartsBelowCallersLiveEsp_HoweverDeepTheCallerIs()
        {
            // Caller has used 600KB of stack: far more than the old fixed 128KB window per depth
            var callerEsp = Flat32MemoryCore.STACK_TOP - 600 * 1024;
            var top = MbbsModule.GetExecute32StackTop(callerEsp, 1);

            top.Should().BeLessThan(callerEsp);
            (top % 16).Should().Be(0u);
            (callerEsp - top).Should().BeLessThan(0x200u);
        }

        [Fact]
        public void NestedCall_WithStackNearlyExhausted_Throws()
        {
            Action act = () => MbbsModule.GetExecute32StackTop(Flat32MemoryCore.STACK_LIMIT + 0x1000, 5);
            act.Should().Throw<InsufficientExecutionStackException>();
        }
    }
}
