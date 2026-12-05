using System;

namespace MBBSEmu.Module
{
    /// <summary>
    ///     Thrown out of a nested 32-bit execution after it crashed and was reported (crash report saved, module disabled),
    ///     so the executions it was nested in unwind and stop instead of running on with a bogus result
    /// </summary>
    public class NestedExecutionCrashedException : Exception
    {
        public NestedExecutionCrashedException(Exception innerException)
            : base($"Nested module execution crashed: {innerException.Message}", innerException)
        {
        }
    }
}
