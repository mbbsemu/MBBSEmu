# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Overview

This directory implements the emulated 16-bit x86 CPU core. It is the innermost execution loop of MBBSEmu — every instruction from every loaded module passes through `CpuCore.Run()` (or single-step `CpuCore.Tick()`). The CPU emulates the integer instruction set, the x87 FPU, flags, and stack operations using a dual-path execution engine: a pointer-based inline byte decoder (`Execute`) for the hot path, and an Iced.Intel-decoded fallback dispatcher (`TickFallback`) for FPU, 32-bit operand-size, boundary-straddling, and uncommon instructions. It delegates external function calls (to MAJORBBS, GALGSBL, etc.) via a callback delegate and dispatches software interrupts to registered handlers.

## Files

| File | Lines | Purpose |
|---|---|---|
| `CPUCore.cs` | ~7,140 | Main execution engine: `Run()` / `Tick()` entry points, inline byte-decoding fast path (`Execute`), Iced.Intel fallback dispatcher (`TickFallback`), shared ALU/shift/flag helpers, all opcode handlers |
| `CpuRegisters.cs` | 104 | Thin delegation wrapper: implements `ICpuRegisters` + `IFpuRegisters` by forwarding to `CpuRegistersStruct` |
| `RegistersStructs.cs` | 558 | Low-level register storage: `CpuRegistersStruct` (explicit layout struct) + `FpuRegistersStruct` |
| `ICpuCore.cs` | 60 | CPU interface: `Reset()`, `Tick()`, `Run()`, `Run(long maxInstructions)`, `Push()`, `Interrupt()` |
| `ICpuRegisters.cs` | 85 | Register interfaces: `ICpuRegisters` (GPRs, segments, flags) + `IFpuRegisters` (FPU stack/control) |
| `IIOPort.cs` | 9 | I/O port interface: `In(channel)` / `Out(channel, byte)` |
| `EnumFlags.cs` | 74 | `[Flags]` enum for x86 FLAGS register bits (CF, PF, AF, ZF, SF, TF, IF, DF, OF, IOPL, NT) |
| `EnumFpuStatusFlags.cs` | 25 | `[Flags]` enum for x87 FPU StatusWord bits (exception flags, condition codes, busy) |
| `EnumFpuControlWordFlags.cs` | 18 | `[Flags]` enum for x87 FPU ControlWord exception masks |
| `EnumArithmeticOperation.cs` | 18 | Enum used by flag evaluation: Addition, Subtraction, Multiplication, Division, shift variants |
| `EnumOperandType.cs` | 13 | Enum identifying operand role: Destination, Source, Count, None |
| `Float80.cs` | ~1,150 | x87 80-bit extended value: exact add/subtract/multiply/divide/square root, FRNDINT, FPREM, FSCALE, FXTRACT, compare, the constants, conversions to and from every memory size; one rounding per operation to the control word's precision and rounding control; masked exception responses and status flags as the 80387 delivers them |

## Class Hierarchy

```
ICpuCore : ICpuRegisters, IDisposable
  └── CpuCore : CpuRegisters, ICpuCore
                   └── CpuRegisters : ICpuRegisters, IFpuRegisters
                          └── (contains) CpuRegistersStruct
                                             └── (contains) FpuRegistersStruct
```

`CpuCore` inherits from `CpuRegisters`, so all register properties (AX, BX, CS, IP, CarryFlag, etc.) are directly accessible as `this.AX`, `Registers.AX`, etc. throughout the opcode handlers. This flat inheritance was chosen for performance — it avoids indirection in the hottest code path.

## CpuRegistersStruct — Register Storage

Uses `[StructLayout(LayoutKind.Explicit)]` to create x86-style register aliasing. Overlapping fields at the same offset let writing to EAX also update AX, AH, and AL:

```
Offset  0: EAX (uint) / AX (ushort) / AL (byte at 0) / AH (byte at 1)
Offset  4: EBX / BX / BL / BH
Offset  8: ECX / CX / CL / CH
Offset 12: EDX / DX / DL / DH
Offset 16: ESP / SP
Offset 20: EBP / BP
Offset 24: ESI / SI
Offset 28: EDI / DI
Offset 32: DS
Offset 34: ES
Offset 36: SS
Offset 38: CS
Offset 40: IP
Offset 42-49: CarryFlag, SignFlag, OverflowFlag, ZeroFlag, DirectionFlag,
              AuxiliaryCarryFlag, InterruptFlag, Halt (individual bools)
Offset 50: FpuRegistersStruct
```

**FLAGS register:** Individual flags are stored as separate bools for fast per-flag access. `F()` assembles them into a packed ushort; `SetF(ushort)` disassembles back. This avoids bitfield manipulation in the hot path where most instructions only touch one or two flags.

**Pointer convention:** `DX:AX` is used as a 32-bit return value / far pointer pair. `GetPointer()` returns `new FarPtr(DX, AX)`. `SetPointer(FarPtr)` sets DX=Segment, AX=Offset. `GetLong()` returns `(DX << 16) | AX`.

**DOS.H interop:** `ToRegs()` serializes AX/BX/CX/DX/SI/DI/CF/FLAGS into a 16-byte span matching the DOS REGS struct layout. `FromRegs()` deserializes.

**Initialization:** `Create()` / `Zero()` sets ControlWord to `0x37F` (all exceptions masked, round-to-nearest) and FPU stack top to 7 (empty stack).

## FpuRegistersStruct — FPU State

The x87 FPU uses a circular 8-slot stack stored in `CpuCore.FpuStack` (a `Float80[8]` array of 80-bit extended values). The struct manages the stack pointer and control state:

- **Stack top** is bits 11-13 of `StatusWord`. `GetStackTop()` extracts it, `SetStackTop()` writes it.
- `GetStackPointer(Register.ST0..ST7)` maps a logical ST(n) register to a physical array index: `stackTop - n`. The result can be negative or wrap, which maps to the circular buffer.
- `PushStackTop()` increments (wraps 7→0). `PopStackTop()` decrements (wraps 0→7).
- `StatusWord` is a field, so `Float80` operations record their exception flags and condition codes in it by reference (`ref Registers.Fpu.StatusWord`).
- **Precision control** (bits 8-9) and **rounding control** (bits 10-11) of `ControlWord` are applied by `Float80` on every operation. `GetRoundingControl()` maps the rounding control to the `MidpointRounding` enum: 0=ToEven, 1=ToNegativeInfinity, 2=ToPositiveInfinity, 3=ToZero.
- `ClearExceptions()` (FCLEX) clears the exception flags, stack fault, error summary and busy bits of the StatusWord; the ControlWord (exception masks) is not changed.

## CpuCore.cs — The Execution Engine

### Constants

- `STACK_BASE = 0xFFFE` — initial SP value
- `STACK_SEGMENT = 0x0` — SS always 0
- `OpcodeCompilerOptimizations = 0` — JIT hint on fallback dispatch methods (deliberately no `AggressiveOptimization`)
- `OpcodeSubroutineCompilerOptimizations = AggressiveInlining` — JIT hint on per-size sub-handlers and shared ALU/shift/flag helpers

`AggressiveOptimization` is used only on `Execute(long maxInstructions)` (the inline byte-decoding fast loop), which uses direct pinned memory pointers and register locals rather than virtual calls. On `TickFallback()` and `Op_*` handlers, `AggressiveOptimization` is deliberately omitted: it opts a method out of tiered compilation and therefore out of Dynamic PGO, which is what lets the JIT devirtualize/inline the `IMemoryCore` calls when the fallback path runs (e.g., FPU-heavy loops). Forced inlining on `TickFallback()` and `GetOperandValue*` is also avoided to keep them small; only the size-specific sub-handlers and shared helpers (`ExecAlu8/16`, `ExecShift8/16`, `EvalSzp8/16`, `Op_Add_8`, `Op_Add_16`, etc.) are forced inline. `_currentInstruction`, `_currentOperationSize` and `Memory` are plain fields, not auto-properties, so the 32-byte `Instruction` struct is read in place rather than copied.

### Key Members

- `Memory` (`IMemoryCore`) — the module's memory space
- `_segments` (`byte**`) — pointer to the memory core's pinned segment base-pointer table (`IMemoryCore.GetSegmentPointerTable()`), or `null` in real mode / custom `IMemoryCore` implementations
- `_flatRealMemory` (`byte*`) — pointer to the pinned 1 MB + 64 KB real-mode memory array (`IMemoryCore.GetSegmentPointer(0)`), or `null` in protected mode
- `_currentInstruction` (`Iced.Intel.Instruction`) — decoded instruction being executed in `TickFallback()`
- `_currentOperationSize` — 1, 2, or 4 (determined from Op0 register size or memory size in `TickFallback()`)
- `_invokeExternalFunctionDelegate` — callback for `CALL FAR` to segments >= 0xFF00
- `_interruptHandlers` (`Dictionary<int, IInterruptHandler>`) — software interrupt dispatch table
- `_ioPortHandlers` (`Dictionary<int, IIOPort>`) — I/O port dispatch table
- `FpuStack` (`Float80[8]`) — x87 FPU data stack
- `InstructionCounter` — total instructions executed since last Reset

### Reset()

The full `Reset(memoryCore, delegate, interruptHandlers, ioPortHandlers)` initializes all state:
1. Stores the external function delegate and handler dictionaries
2. Queries `memoryCore` for `GetSegmentPointer(0)` (`_flatRealMemory` in real mode) or `GetSegmentPointerTable()` (`_segments` in protected mode)
3. Zeros all registers
4. Sets BP=SP=`STACK_BASE`, SS=`STACK_SEGMENT`, ES=0xFFFF
5. Pushes `uint.MaxValue` (0xFFFFFFFF) as the end-of-execution sentinel — when `RETF` pops CS=0xFFFF, it sets `Halt=true`

The lightweight `Reset()` / `Reset(stackBase)` overloads just reinitialize registers and the sentinel without changing the memory core or delegates. Used when reusing an ExecutionUnit for a new subroutine call within the same module.

### Dual-Path Execution: `Run()`, `Tick()`, `Execute()`, and `TickFallback()`

Execution enters through one of three `ICpuCore` methods:
- **`Run()`** (`Execute(long.MaxValue)`) — runs continuously until `Registers.Halt` is set (used by `ExecutionUnit` for module execution)
- **`Run(long maxInstructions)`** (`Execute(maxInstructions)`) — runs up to `maxInstructions` instructions or until `Registers.Halt` is set (used by `ExeRuntime` for batched execution between screen flushes and by `MBBSEmu.CPU.Benchmark`)
- **`Tick()`** (`Execute(1)`) — executes a single instruction (used by unit tests and single-step callers)

#### 1. Fast Path (`Execute(long maxInstructions)`)

`Execute` caches the 8 16-bit general-purpose registers in a stack-allocated `ushort* gpr = stackalloc ushort[8]` and caches the current `CS`, `DS`, `SS`, and `ES` segment pointers (`csBase`, `dsBase`, `ssBase`, `esBase`). When a fast segment pointer is available (`_flatRealMemory != null` in real mode, or `_segments[cs] != null` for full 64 KB protected-mode segments) and `IP <= 0xFFF0`, `Execute` decodes and executes 16-bit integer instructions directly from raw bytes in a tight loop:

1. **Prefix scan**: Strips segment overrides (`26`/`2E`/`36`/`3E`) and `REPNE`/`REPE` (`F2`/`F3`), while enforcing the 15-byte x86 instruction length limit. If `66`/`67`/`0F` or an unknown prefix is encountered, routes to `FallbackInstruction`.
2. **Inline opcode switch**: Dispatches directly on the primary opcode byte (`0x00..0xFF`) and ModR/M byte. Memory operands are resolved via `CalcEa16` (`ModRM` + displacement) and accessed directly through pinned segment pointers when the offset does not straddle `0xFFFF`, falling back to `Memory.Get*/Set*` otherwise.
3. **State synchronization**: Before calling external delegates (`_invokeExternalFunctionDelegate`), `TickFallback()`, or rethrowing an exception (`SyncFromException`), the loop writes back the current GPRs, `IP`, `InstructionCounter`, and `stateSynced = true` so external code and exception handlers always observe exact architectural state.

#### 2. Fallback Path (`TickFallback()`)

Instructions that are not handled inline by the fast loop route to `Fallback:`, which synchronizes `IP` and `InstructionCounter` and invokes `TickFallback()`:
- x87 FPU instructions (`0xD8..0xDF`)
- 32-bit operand/address size instructions (`0x66`/`0x67` prefixes)
- Instructions starting at `IP >= 0xFFF1` (within 15 bytes of segment end, where decoding could straddle `0xFFFF`)
- Segments without a full 64 KB raw pointer (e.g., `InstructionList`-only test segments or short segments)
- Uncommon/complex opcodes (`ENTER`, `IRET`, `LOOP*`, `XLATB`, `SHLD`, `RCL`/`RCR`/`ROL`/`ROR`, `CMPS*`, `SCAS*`, `LODS*`, etc.)

`TickFallback()` executes a single instruction using `Iced.Intel`:

```
1. Fetch:    _currentInstruction = Memory.GetInstruction(CS, IP)
2. Size:     _currentOperationSize = GetCurrentOperationSize()
3. Counter:  InstructionCounter++
4. Dispatch: switch (_currentInstruction.Mnemonic) → Op_XXX()
5. Advance:  IP += instruction.Length  (unless handler already set IP)
```

In `ProtectedModeMemoryCore`, `GetInstruction(CS, IP)` decodes directly from the live byte array at `CS:IP` using a zero-allocation `SegmentCodeReader` and reusable `Iced.Intel.Decoder` when raw segment memory exists (ensuring self-modifying code and reused buffers are never stale), or reads from the pre-built `InstructionList` for instruction-only test segments.

The dispatch switch in `TickFallback()` has ~100 cases organized into two groups:
- **Control-flow instructions** (jumps, calls, returns, loops, iret) — handler sets IP directly, then `return` from `TickFallback()` to skip the IP increment
- **Non-control-flow instructions** (arithmetic, logic, memory, FPU, string, I/O) — handler executes, then falls through to `IP += Length`

### Shared Arithmetic, Shift, and Flag Helpers

To guarantee identical flag and result semantics between the fast path (`Execute`) and the fallback path (`TickFallback` / `Op_*`), both paths call the same `[MethodImpl(AggressiveInlining)]` helpers:

- `EvalSzp8(byte res)` / `EvalSzp16(ushort res)` — updates `ZeroFlag`, `SignFlag`, and `ParityFlag`
- `ExecAlu8(int aluOp, byte dst, byte src)` / `ExecAlu16(int aluOp, ushort dst, ushort src)` — computes `ADD` (0), `OR` (1), `ADC` (2), `SBB` (3), `AND` (4), `SUB` (5), `XOR` (6), `CMP` (7) and updates `CF`, `OF`, `AF`, `ZF`, `SF`, `PF`
- `ExecInc8/16`, `ExecDec8/16`, `ExecNeg8/16` — computes `INC`, `DEC` (preserving `CF`), and `NEG` with exact flags
- `ExecShift8(int subOp, byte bSrc, int count)` / `ExecShift16(int subOp, ushort wSrc, int count)` — computes `SHL` (4), `SHR` (5), `SAR` (7) with exact `CF`, `OF`, `ZF`, `SF`, `PF`

### Instruction Handler Pattern (Fallback Path)

Every fallback ALU instruction delegates its 8-bit and 16-bit cases to the shared helpers (and handles 32-bit via `Flags_Evaluate*`):

```csharp
// Top-level dispatcher (OpcodeCompilerOptimizations, no forced inlining)
private void Op_Add(bool addCarry = false)
{
    var result = _currentOperationSize switch
    {
        1 => Op_Add_8(addCarry),
        2 => Op_Add_16(addCarry),
        4 => Op_Add_32(addCarry),
        _ => throw new Exception("Unsupported Operation Size")
    };
    WriteToDestination(result);
}

// Per-size sub-handler (OpcodeSubroutineCompilerOptimizations = AggressiveInlining)
private byte Op_Add_8(bool addCarry)
{
    var destination = GetOperandValueUInt8(Op0Kind, Destination);
    var source = GetOperandValueUInt8(Op1Kind, Source);
    return ExecAlu8(addCarry ? 2 : 0, destination, source);
}
```

This three-tier pattern (dispatch → size select → compute+flags+write) is consistent across ADD, SUB, AND, OR, XOR, INC, DEC, NEG, CMP, TEST, SHL, SHR, SAR, RCR, RCL, ROR, SHLD, etc. When adding a new instruction, follow this same pattern.

ADC reuses `Op_Add(addCarry: true)`, and SBB follows the same pattern for subtraction with borrow.

### Operand Extraction

Size-aware getters read operand values from registers, immediates, or memory:

- `GetOperandValueUInt8(OpKind, EnumOperandType)` → byte
- `GetOperandValueUInt16(OpKind, EnumOperandType)` → ushort
- `GetOperandValueUInt32(OpKind, EnumOperandType)` → uint
- Signed variants: `GetOperandValueInt8/16/32()` — identical but return signed types
- FPU: `GetOperandValueFloat80(OpKind, EnumOperandType, out bool memoryOperandDenormal)` (a register of the FPU stack, or a 32-, 64- or 80-bit memory operand converted exactly), `GetFpuDestinationIndex()` (the register an arithmetic instruction writes)

Each getter handles these `OpKind` cases:
- `OpKind.Register` — read from `Registers.GetValue(register)`, using Op0Register (Destination), Op1Register (Source), or Op2Register (Count). For implicit-accumulator instructions (like 1-operand IMUL), `Op1Register == Register.None` triggers reading from AL/AX.
- `OpKind.Immediate8/16/32/8to16/8to32` — read constant from instruction
- `OpKind.Memory` — compute offset via `GetOperandOffset()`, then read from `Memory.GetByte/Word/DWord(segment, offset)` where segment is `Registers.GetValue(_currentInstruction.MemorySegment)`
- `OpKind.MemorySegSI` / `OpKind.MemorySegDI` — special forms for string instructions

### GetOperandOffset — Address Computation

Computes the effective address offset for memory operands. Handles x86-16 addressing modes:

- `MemoryBase == DS/None` — just displacement
- `MemoryBase == BP` — `displacement + BP [+ MemoryIndex register]`
- `MemoryBase == BX` — `displacement + BX [+ MemoryIndex register]`
- `MemoryBase == SI` — `displacement + SI`
- `MemoryBase == DI` — `displacement + DI`
- `OpKind.NearBranch16` — direct branch target offset

### WriteToDestination

Writes the result back to wherever Op0 points:
- Register: `Registers.SetValue(Op0Register, result)` — dispatches to byte/ushort/uint setter based on `_currentOperationSize`
- Memory: `Memory.SetByte/Word/DWord(segment, offset, result)`
- `WriteToSource()` — rare variant that writes to Op1 (used by XCHG and a few others)

### GetCurrentOperationSize

Determines if the current instruction operates on 8, 16, or 32 bits by inspecting Op0:
- If Op0 is a Register: uses `register.GetSize()` (1 for AL/BL/etc, 2 for AX/BX/etc, 4 for EAX/EBX/etc)
- If Op0 is Memory: uses `MemorySize` (UInt8→1, UInt16→2, UInt32→4)
- Returns -1 for instructions where size doesn't apply (FPU, control flow, etc.)

### Flag Evaluation

Three method families, each overloaded for byte/ushort/uint:

**`Flags_EvaluateCarry(EnumArithmeticOperation, result, destination, source)`**
- Addition: `(source + destination) > TypeMax` (uses widened arithmetic to detect carry)
- Subtraction: `result > destination` (unsigned comparison)
- Shifts: `result != 0` (shifted-out bit)
- Does not touch `AuxiliaryCarryFlag`; arithmetic handlers set AF themselves as `((destination ^ source ^ result) & 0x10) != 0`
- INC/DEC never call it — they preserve CF, as on hardware

**`Flags_EvaluateOverflow(EnumArithmeticOperation, result, destination, source)`**
- Addition: pos+pos=neg or neg+neg=pos (sign mismatch detection via `IsNegative()`)
- Subtraction: neg-pos=pos or pos-neg=neg
- Shifts: only evaluated when count==1; checks MSB change via `IsFlagSet()` XOR CarryFlag
- ShiftArithmeticRight: always false (by definition)
- ShiftRight: checks if original MSB was set

**`Flags_EvaluateSignZero(result)`**
- ZeroFlag = `result == 0`
- SignFlag = `result.IsNegative()` (checks MSB for the given width)

### CALL Instruction — External Function Bridge

This is the most important instruction in the emulator. Every MajorBBS/Worldgroup SDK API call (MAJORBBS, GALGSBL, PHAPI, etc.) flows through CALL FAR. The `Op_Call()` method handles five distinct call types:

**1. `CALL FAR` to segment > 0xFF00 — Direct exported module call** (`OpKind.FarBranch16` with selector > 0xFF00)

This is the primary path for SDK API calls. When module code has been relocated, imported function references become far calls to virtual segments (0xFFFF=MAJORBBS, 0xFFFE=GALGSBL, etc.) with the ordinal as the offset:

```
Stack before:                    Stack after ENTER simulation:
                                 [SP]   → saved BP
                                 [SP+2] → return IP (next instruction)
                                 [SP+4] → return CS
                                 [SP+6] → parameter 0  ← BP+6
                                 [SP+8] → parameter 1  ← BP+8
                                 ...
```

Steps:
1. Push CS (return segment) and IP+Length (return offset) to stack
2. Simulate `ENTER`: push BP, set BP=SP — this creates the stack frame that `ExportedModuleBase.GetParameter()` reads from at `[BP+6]`, `[BP+8]`, etc.
3. Save `ipBeforeCall` to detect control transfers
4. Invoke `_invokeExternalFunctionDelegate(segment, ordinal)` — this calls through to `ExportedModule.Invoke()` which dispatches to the C# implementation of the SDK function
5. **Normal return path** (IP unchanged): simulate `LEAVE` + `RETF` — SP=BP, pop BP, pop IP, pop CS. The C# function's return value is already in the AX register (or DX:AX for 32-bit returns).
6. **Control transfer path** (IP changed by delegate): return immediately without stack cleanup. This handles cases like `longjmp()` where the exported function redirects execution elsewhere.

**2. `CALL FAR` to normal segment** (`OpKind.FarBranch16` with selector <= 0xFF00)

Standard inter-segment call within module code. Pushes CS:IP, sets CS=selector, IP=target. Used for calls between DLL segments within the same module.

**3. `CALL NEAR`** (`OpKind.NearBranch16`)

Intra-segment call. Pushes only IP of next instruction, sets IP to target. CS unchanged.

**4. Indirect `CALL FAR` via memory** (`OpKind.Memory` with `IsCallFarIndirect`)

Handled by `Op_Call_CarFarIndirect_M16()`. This is the second-most common path for SDK calls — it occurs when module code calls through a function pointer stored in memory (e.g., callback tables, vtable-style dispatch):

1. Push CS:IP to stack
2. Read the target far pointer from memory at `[MemorySegment:offset]`
3. **Key detail:** If the memory segment is < 0xFF00 (normal memory), read a 4-byte far pointer from that location. If the segment is >= 0xFF00 (already an exported module segment), construct the pointer directly from segment:offset — this handles cases where the imported name table segment is used as the base for the indirect call.
4. Set CS:IP to the loaded pointer
5. If CS > 0xFF00 (it's an exported module): simulate ENTER, invoke delegate, simulate LEAVE+RETF (same pattern as case 1)
6. If CS <= 0xFF00: just continue execution at the new CS:IP (intra-module far call through pointer)

**5. Indirect `CALL NEAR` via memory** (`OpKind.Memory` with `IsCallNearIndirect`)

Reads a 16-bit offset from memory, pushes return IP, sets IP to the loaded offset. Used for function pointer calls within the same segment.

### RETF — Execution Termination

`Op_Retf()` pops IP then CS from the stack. The critical line: `Registers.Halt |= Registers.CS == 0xFFFF`. When the sentinel value pushed during `Reset()` is reached (CS=0xFFFF), execution stops. `Op_Ret()` (near return) pops only IP but also checks the halt condition. Both handle optional `RETF imm16` by advancing SP.

### INT — Software Interrupts

`Op_Int()` simply looks up the vector in `_interruptHandlers` and calls `Handle()`. The handlers are injected via `Reset()`. Common vectors: INT 21h (DOS API), INT 10h (video), INT 1Ah (time), INT 3Eh (MajorBBS), INT 7Bh (Btrieve).

### String Instructions and REP Prefix

String operations (MOVSB, MOVSW, STOSB, STOSW, LODSB, LODSW, SCASB, CMPSB) use the `Repeat()` helper:

```csharp
private void Repeat(Action action, bool isRepeCompatible = false)
{
    if (IsRepInstruction())
        Op_Rep(action, isRepeCompatible);  // loops CX times, checks REPE/REPNE conditions
    else
        action.Invoke();  // single execution
}
```

Each string op lambda increments/decrements SI and/or DI based on `DirectionFlag` (CLD=forward, STD=backward).

### FPU Instructions

FPU operations work with `FpuStack[8]` (`Float80`) indexed via `Registers.Fpu.GetStackPointer(ST_register)`. Every arithmetic result is rounded once, as the coprocessor does, to the precision and rounding control of the ControlWord; exception flags (IE, DE, ZE, OE, UE, PE), C1 and the condition codes go to the StatusWord. Results are the masked responses (MBBSEmu raises no FPU exception):
- Load instructions (`FLD`, `FILD`, `FLD1`, `FLDPI`, `FLDZ`, `FLDL2E`, `FLDL2T`, `FLDLG2`, `FLDLN2`, `FLDCW`): push a value onto the FPU stack (32-, 64- and 80-bit and integer loads are exact)
- Store instructions (`FST`, `FSTP`, `FSTCW`, `FSTSW`, `FIST`, `FISTP`): pop/read from stack to memory or register; FIST/FISTP store 16, 32 or 64 bits rounded by the rounding control, and the integer indefinite when the value does not fit
- Arithmetic (`FADD`, `FSUB`, `FMUL`, `FDIV`, `FADDP`, `FSUBP`, `FMULP`, `FDIVP`, `FSUBR`, `FSUBRP`, `FDIVR`, `FDIVRP`): a memory operand works on ST(0), the register forms on their first operand (ST(0) or ST(i)); the `-P` forms then pop
- Comparison (`FCOM`, `FCOMP`, `FCOMPP`, `FTST`): set FPU condition codes in StatusWord
- Math (`FSQRT`, `FSCALE`, `FRNDINT`, `FPREM`, `FXTRACT`): exact, through `Float80`; the transcendentals (`FSIN`, `FCOS`, `FSINCOS`, `FPTAN`, `FPATAN`, `F2XM1`, `FYL2X`, `FYL2XP1`) compute through `double` with C# `Math` functions: `FPATAN`, `F2XM1`, `FYL2X` and `FYL2XP1` agree with a 387 to about 52 bits, `FSIN`/`FCOS`/`FSINCOS`/`FPTAN` only for |ST(0)| < 2 away from pi/2 (ST(0) is rounded to double, and the reduction by pi and a zero of the cosine or pole of the tangent magnify that; as few as 43 bits up to 2^13); `F2XM1` and `FYL2XP1` take x * (u - 1) / log2(u) on a double u so that a small ST(0) keeps its precision; a NaN or unsupported operand gives what `Float80.Multiply` gives (the quiet NaN, IE only for a signalling one; FSINCOS/FPTAN push it twice); |ST(0)| < 2^-68 gives ST(0) itself (sin, tan) or 1 (cos) with PE, DE and UE as a 387 raises them; operands outside `double`'s range are handled in `Float80` (`FPATAN` scales both by one power of two and returns the quotient ST(1) / ST(0) when a positive ST(0)'s exponent exceeds ST(1)'s by more than 40, `FYL2X` takes the logarithm from the exponent and the significand, and as log2(1 + d) with d = ST(0) - 1 for ST(0) in [0.5, 2), the products with ST(1) are `Float80` rounded to 64 bits whatever the precision control, as a 387's transcendentals ignore it), and `FSIN`/`FCOS`/`FSINCOS`/`FPTAN` set C2, clear C1 and leave ST(0) unchanged for |ST(0)| >= 2^63, and give the real indefinite with IE, C1 and C2 cleared for an infinite ST(0)
- Control (`FXCH`, `FCHS`, `FABS`, `FCLEX`): swap, negate, absolute value, clear the StatusWord's exception flags

The `-P` suffix variants (FADDP, FMULP, etc.) pop the stack after operation. `FCOMPP` pops twice. `SAHF` transfers FPU condition codes to CPU flags (AH→FLAGS), enabling conditional jumps after FPU comparisons.

### Stack Operations

- `Push(ushort)`: `SP -= 2; Memory.SetWord(SS, SP, value)`
- `Push(uint)`: `SP -= 4; Memory.SetDWord(SS, SP, value)`
- `Pop()`: reads word at SS:SP, then `SP += 2`
- `PopDWord()`: reads dword at SS:SP, then `SP += 4`
- All marked `[AggressiveInlining]` — these are called extremely frequently

### I/O Port Instructions

`Op_In()` and `Op_Out()` dispatch to `_ioPortHandlers[port].In(channel)` / `.Out(channel, byte)`. The PIT (Programmable Interval Timer) is the primary I/O device registered on ports 0x40-0x43.

## CpuCore32 — 32-bit PE32 Core

`CpuCore32.cs` / `CpuCore32.Fast.cs` run 32-bit Windows PE32 modules on `Flat32MemoryCore` (one flat 4GB space, 64KB pages; imports are virtual thunk addresses in `0xFE000000..0xFEFFFFFF`, handled at the top of `Tick()`). Same dual-path design as the 16-bit core:

- **`Tick()`** — one Iced-decoded instruction, dispatched on `Mnemonic`. `Flat32MemoryCore.GetInstruction32` caches decoded instructions per 4KB code subpage; every write path invalidates the subpages it touches, so self-modifying code stays correct.
- **`Run(n)` → `ExecuteFast()`** — decodes the hot integer opcodes straight from the code page with GPRs in a local `uint*` array (x86 encoding order: EAX, ECX, EDX, EBX, ESP, EBP, ESI, EDI). It also handles the common x87 forms via `ExecX87` (loads/stores, float/double/int arithmetic, compares, FXCH/FCHS/FABS/FLD1/FLDZ, FLDCW/FNSTCW/FNSTSW). Anything it doesn't handle (prefixes, SSE, transcendental/rare x87, string ops, MUL/DIV, within 15 bytes of a page end, thunk/unmapped EIP) stops the loop with state written back, and `Run` executes that instruction with `Tick()`. `FastFirstByte` gates entry so runs of fallback-only instructions skip the register load/store.
- **Invariants:** flag/result logic is shared (`ExecAlu8/16/32`, `ExecShift8/32`, `ExecImul32`, `EvalSzp*`, and for x87 `FpuPush`, `FpuArith`, `FpuCompare`, `FpuStore*`), never duplicated; a fast-path case must not change state before it's certain to complete (bail with `goto Done` first); EIP is only advanced after the instruction succeeds, so faults leave EIP on the faulting instruction.
- **Tests:** `Cpu32_FastPath_Tests` runs random programs in lockstep through `Run(1)` and `Tick()` and compares full state after every instruction. When adding an opcode to `ExecuteFast`, add it to that generator (and `FastFirstByte`).
- **Bulk REP:** forward `REP MOVS`/`STOS` use `Flat32MemoryCore.CopyBytes32`/`FillPattern32` unless the destination starts inside the source run.

## Relationship to Other Components

- **Memory** (`IMemoryCore`): Passed to `Reset()`. Every `GetOperandValue*()` and `WriteToDestination()` reads/writes through it. `GetInstruction()` fetches decoded Iced instructions.
- **Iced.Intel**: External library providing x86 instruction decoding. `Instruction`, `Mnemonic`, `OpKind`, `Register`, `MemorySize` are all Iced types. The CPU doesn't encode instructions — it only decodes and executes.
- **ExecutionUnit** (`HostProcess/ExecutionUnits/`): Creates and owns `CpuCore` instances. Provides the `InvokeExternalFunctionDelegate` closure that bridges to exported modules.
- **IInterruptHandler** (`DOS/Interrupts/`): Implements software interrupt logic. Registered during `Reset()`.
- **IIOPort** (`BIOS/ProgrammableIntervalTimer.cs`): Implements port-mapped I/O. Registered during `Reset()`.

## Testing

CPU instruction tests live in `MBBSEmu.Tests/CPU/`. Each file tests one instruction (e.g., `ADD_Tests.cs`, `FMUL_Tests.cs`). Tests extend `CpuTestBase` which provides:
- `mbbsEmuCpuCore` — a configured CpuCore instance
- `mbbsEmuMemoryCore` — memory for loading test code
- `mbbsEmuCpuRegisters` — register access for assertions

Tests assemble small instruction sequences, execute them, and verify register/memory/flag state.

## Adding a New Instruction

1. **Always implement the `TickFallback()` path first** (required for instructions near `0xFFF1..0xFFFF`, `InstructionList`-only test segments, and 32-bit prefixes):
   - Add a new `case Mnemonic.XXX:` entry in the `TickFallback()` switch (control-flow → `return` section, or non-control-flow → `break` section)
   - Create `Op_XXX()` method with `[MethodImpl(OpcodeCompilerOptimizations)]`
   - If the instruction has size variants, create `Op_XXX_8()`, `Op_XXX_16()`, `Op_XXX_32()` with `[MethodImpl(OpcodeSubroutineCompilerOptimizations)]`
   - Use `GetOperandValue*()` to read operands, compute result, call `Flags_Evaluate*()` (or shared helpers like `ExecAlu8/16`, `ExecShift8/16`, `EvalSzp8/16`) as appropriate, and call `WriteToDestination()` to store result
2. **If the instruction is a hot 16-bit integer opcode, also add it to the `Execute()` fast path**:
   - Add the opcode byte case(s) to the `switch (op)` in `Execute(long maxInstructions)`
   - Share any non-trivial arithmetic or flag logic via a `[MethodImpl(MethodImplOptions.AggressiveInlining)]` helper called by both `Execute()` and `Op_XXX()` so the two paths cannot diverge
   - Ensure `ip` and `InstructionCounter` are synced before any external call or exception (`SyncFromException`)
3. **Add unit tests in `MBBSEmu.Tests/CPU/XXX_Tests.cs` extending `CpuTestBase`**:
   - Test both the fast path (`IP = 0`) and the fallback path (e.g., placing the instruction at `IP = 0xFFF2` or calling `TickFallback()`) to verify identical behavior across both execution engines
