using System;

namespace MBBSEmu.HostProcess
{
    /// <summary>
    ///     A module failed to initialize while being added (e.g. a 32-bit DLL's DllMain returned FALSE or crashed), so it
    ///     must not be registered as loaded
    /// </summary>
    public class ModuleInitializationException : Exception
    {
        public ModuleInitializationException(string message) : base(message)
        {
        }
    }
}
