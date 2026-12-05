using MBBSEmu.BIOS;
using MBBSEmu.CPU;
using MBBSEmu.Date;
using MBBSEmu.DOS.Interrupts;
using MBBSEmu.HostProcess.ExportedModules;
using MBBSEmu.HostProcess.ExportedModules.Win32;
using MBBSEmu.IO;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using System;
using System.Collections.Generic;

namespace MBBSEmu.HostProcess.ExecutionUnits
{
    /// <summary>
    ///     Represents a single execution unit, everything that is required for a portion of code within a module
    ///     to be executed, including CPU, Memory, Registers, and Module Exports
    /// </summary>
    public class ExecutionUnit : IDisposable
    {
        /// <summary>
        ///     Module dedicated CPU Core
        /// </summary>
        public readonly ICpuCore ModuleCpu;

        /// <summary>
        ///     Module dedicated CPU Registers
        /// </summary>
        public readonly ICpuRegisters ModuleCpuRegisters;

        /// <summary>
        ///     Module Memory Space
        /// </summary>
        public readonly IMemoryCore ModuleMemory;

        /// <summary>
        ///     Exported Modules to be called from the CPU
        /// </summary>
        public readonly Dictionary<ushort, IExportedModule> ExportedModuleDictionary;

        public string Path { get; init; }

        public ExecutionUnit(IMemoryCore moduleMemory, IClock clock, IFileUtility fileUtility, Dictionary<ushort, IExportedModule> exportedModuleDictionary, IMessageLogger logger, string path, Win32ExportBridge win32Bridge = null)
        {
            if (moduleMemory is Flat32MemoryCore)
            {
                var cpu32 = new CpuCore32(logger);
                if (win32Bridge != null)
                    cpu32.SetExternal32Delegate(thunk => win32Bridge.InvokeThunk(thunk, cpu32));
                ModuleCpu = cpu32;
            }
            else
            {
                ModuleCpu = new CpuCore(logger);
            }
            ModuleCpuRegisters = ModuleCpu;
            ModuleMemory = moduleMemory;
            ExportedModuleDictionary = exportedModuleDictionary;
            Path = path;

            ModuleCpu.Reset(
                ModuleMemory,
                ExternalFunctionDelegate,
                new List<IInterruptHandler>
                {
                    new Int21h(ModuleCpuRegisters, ModuleMemory, clock, logger, fileUtility, null, null,
                        new TextWriterStream(new UiSafeConsoleWriter(() => Console.Error, logger.Error)), path),
                    new Int3Eh(),
                    new Int1Ah(ModuleCpuRegisters, ModuleMemory, clock)
                },
                ioPortHandlers: new Dictionary<int, IIOPort>
                {
                    { InterruptMaskRegister.Port, new InterruptMaskRegister() }
                });
        }

        public void Dispose()
        {
            ModuleCpu.Dispose();
        }

        private ReadOnlySpan<byte> ExternalFunctionDelegate(ushort ordinal, ushort functionOrdinal)
        {
            if (!ExportedModuleDictionary.TryGetValue(ordinal, out var exportedModule))
                throw new Exception(
                    $"Unknown or Unimplemented Imported Module: {ordinal:X4}");

            //Because EU's can be nested, we always need to ensure that the current module is using the
            //registers associated with this EU
            exportedModule.SetRegisters(ModuleCpuRegisters);

            return exportedModule.Invoke(functionOrdinal);
        }

        /// <summary>
        ///     Begins emulated x86 Execution at the given entry point
        /// </summary>
        /// <param name="entryPoint">Pointer to segment:offset emulation is to begin at</param>
        /// <param name="channelNumber">Channel Number code is being executed for (used to Set State of Exported Modules)</param>
        /// <param name="simulateCallFar">Simulating a CALL FAR pushes CS:IP to the stack and sets BP=SP</param>
        /// <param name="bypassState">Some method pointers don't require the Exported Module to have a state set</param>
        /// <param name="initialStackValues">Values to be on the stack at the start of emulation (arguments passed in)</param>
        /// <param name="initialStackPointer">Initial SP offset (used to shift SP as to not overlap memory space on nested execution)</param>
        /// <returns></returns>
        public ICpuRegisters Execute(FarPtr entryPoint, ushort channelNumber, bool simulateCallFar = false, bool bypassState = false, Queue<ushort> initialStackValues = null, ushort initialStackPointer = CpuCore.STACK_BASE)
        {
            //Reset Registers to Startup State for the CPU
            ModuleCpu.Reset(initialStackPointer);

            //Reset Registers
            ModuleCpuRegisters.CS = entryPoint.Segment;
            ModuleCpuRegisters.IP = entryPoint.Offset;

            //Any parameters that need to be passed into the function
            if (initialStackValues != null)
            {
                //Push Parameters
                while (initialStackValues.TryDequeue(out var valueToPush))
                    ModuleCpu.Push(valueToPush);
            }

            //Simulating a CALL FAR
            if (simulateCallFar)
            {
                //Set stack to simulate CALL FAR
                ModuleCpuRegisters.BP = ModuleCpuRegisters.SP;
                ModuleCpu.Push(ushort.MaxValue); //CS
                ModuleCpu.Push(ushort.MaxValue); //IP
            }

            foreach (var em in ExportedModuleDictionary.Values)
            {
                //Things like TEXT_VARIABLES don't need us to re-setup the state, the Exported Functions are already setup properly
                if (!bypassState)
                    em.SetState(channelNumber);

                em.SetRegisters(ModuleCpuRegisters);
            }

            //Run until complete
            ModuleCpu.Run();

            //Return Registers if we're not updating state on exit
            if (bypassState || initialStackValues is { Count: > 0 })
                return ModuleCpuRegisters;

            //Update Our State
            ExportedModuleDictionary[Majorbbs.Segment].UpdateSession(channelNumber);
            return ModuleCpuRegisters;
        }

        /// <summary>
        ///     Begins emulated 32-bit x86 execution at the given flat virtual address.
        /// </summary>
        public ICpuRegisters Execute32(uint entryAddress, ushort channelNumber, bool bypassState = false,
            Queue<uint> initialStackValues32 = null, uint initialStackTop = Flat32MemoryCore.STACK_TOP)
        {
            var cpu32 = (CpuCore32)ModuleCpu;
            cpu32.Reset32(initialStackTop);

            if (initialStackValues32 != null)
            {
                while (initialStackValues32.TryDequeue(out var valueToPush))
                    cpu32.PushDWord(valueToPush);
            }

            // Return address sentinel so RET cleanly halts execution
            cpu32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            ModuleCpuRegisters.EIP = entryAddress;

            foreach (var em in ExportedModuleDictionary.Values)
            {
                if (!bypassState)
                    em.SetState(channelNumber);

                em.SetRegisters(ModuleCpuRegisters);
            }

            ModuleCpu.Run();

            if (bypassState)
                return ModuleCpuRegisters;

            ExportedModuleDictionary[Majorbbs.Segment].UpdateSession(channelNumber);
            return ModuleCpuRegisters;
        }
    }
}
