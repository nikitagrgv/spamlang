using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Spamlang.Backend;

public class IRInterpreterException : Exception
{
    public IRInterpreterException(string message) : base(message)
    {
    }
}

public class IRDivisionByZeroException : IRInterpreterException
{
    public IRDivisionByZeroException() : base("Division by zero")
    {
    }
}

public class IRInvalidMemoryAddressException : IRInterpreterException
{
    public IRInvalidMemoryAddressException(ulong addr) : base($"Invalid memory address: 0x{addr:x8}")
    {
    }
}

public class IRUnalignedAccessException : IRInterpreterException
{
    public IRUnalignedAccessException(ulong addr, IRType type) : base($"Type \"{type.Name}\" with alignment {type.Alignment} accessed by unaligned address 0x{addr:x8}")
    {
    }
}

public class IRInvalidRegisterException : IRInterpreterException
{
    public IRInvalidRegisterException(int id) : base($"Invalid register id: {id}")
    {
    }
}

public class IRInvalidOperandTypeException : IRInterpreterException
{
    public IRInvalidOperandTypeException(IRValue operand) : base($"Unexpected operand type \"{operand.GetType().Name}\"")
    {
    }
}

public class IRFunctionNotFoundException : IRInterpreterException
{
    public IRFunctionNotFoundException(string name) : base($"Function {name} not found")
    {
    }
}

public class IRUnexpectedSignatureException : IRInterpreterException
{
    public IRUnexpectedSignatureException(IRFunction func) : base($"Unexpected signature for {func.Name}. Expected {func.LoweredSignature}")
    {
    }
}

public class IRInvalidException : IRInterpreterException
{
    public IRInvalidException(string message) : base(message)
    {
    }
}

public class IRUnexpectedTypeKindException : IRInterpreterException
{
    public IRUnexpectedTypeKindException(IRInstruction instr, IRTypeKind kind) : base($"Unexpected type kind \"{kind}\" in instruction %w{instr.Id}")
    {
    }
}

public class IRInterpreter
{
    private IRModule _module;

    // Memory layout:
    // 0x0000000000000000...0x8000000000000000 - Skipped. For catching nullptr dereferences and bad addresses.
    // 0x8000000000000000...0xFFFFFFFFFFFFFFFF - _memory. For alloca-s
    // Memory is shared between all frames.
    // Frames are separated by gaps of 256 bytes filled with 0xCD - for catching OOB accesses.

    private const ulong MemoryStartAddress = 0x8000000000000000;

    private const int FrameGapSize = 256;
    private const int AllocaGapSize = 32;

    private const byte GapTag = 0xED;
    private const byte UninitializedTag = 0xCD;

    private List<byte> _memory = new();

    // TODO: Flat list + indices list
    private List<List<IRInterpreterValue>> _frameRegisters = new();
    private List<int> _frameMemoryOffsets = new();

    private Dictionary<ulong, Delegate> _funcOverrides = new();

    public IRInterpreter(IRModule module)
    {
        Debug.Assert(BitConverter.IsLittleEndian, "Only little endian is supported");

        _module = module;
    }

    public void OverrideFunction(string name, Delegate impl)
    {
        IRFunction? func = FindFunction(name);
        if (func == null)
        {
            throw new IRFunctionNotFoundException(name);
        }

        // TODO#
    }

    // TODO: Support calling functions with arguments and return values
    public void RunFunction(string name)
    {
        IRFunction? func = FindFunction(name);
        if (func == null)
        {
            throw new IRFunctionNotFoundException(name);
        }

        if (func.LoweredSignature.ParamTypes.Count != 0)
        {
            throw new IRUnexpectedSignatureException(func);
        }

        // TODO#
    }

    private IRInterpreterValue? RunFunction(IRFunction func, List<IRInterpreterValue> args)
    {
        if (func.BasicBlocks.Count == 0)
        {
            throw new IRInvalidException("Function has no basic blocks");
        }

        if (func.Params.Count != args.Count)
        {
            throw new IRInvalidException($"Invalid call of function \"{func.Name}\". Expected {func.Params.Count} arguments, got {args.Count}");
        }

        PushFrame();

        for (int i = 0; i < func.Params.Count; i++)
        {
            IRParam param = func.Params[i];
            IRInterpreterValue value = args[i];
            SetRegister(param, value);
        }

        bool exit = false;
        IRInterpreterValue? returnValue = null;
        foreach (IRBasicBlock block in func.BasicBlocks)
        {
            foreach (IRInstruction instr in block.Instructions)
            {
                ExecuteInstruction(instr, ref exit, ref returnValue);

                if (exit)
                {
                    break;
                }
            }

            if (exit)
            {
                break;
            }
        }

        PopFrame();

        if (func.LoweredSignature.ReturnType != IRType.Void && returnValue == null)
        {
            throw new IRInvalidException($"Function {func.Name} must return value");
        }

        return returnValue;
    }

    private void ExecuteInstruction(IRInstruction instr, ref bool exit, ref IRInterpreterValue? returnValue)
    {
        switch (instr)
        {
            case IRInstructionAlloca alloca:
                ExecuteAlloca(alloca);
                break;
            case IRInstructionLoad load:
            {
                ExecuteLoad(load);
                break;
            }
            case IRInstructionStore store:
            {
                ExecuteStore(store);
                break;
            }
            case IRInstructionUnary unary:
            {
                ExecuteUnary(unary);
                break;
            }
            case IRInstructionBinary binary:
            {
                ExecuteBinary(binary);
                break;
            }
            case IRInstructionCall call:
            {
                ExecuteCall(call);
                break;
            }
            case IRInstructionCast cast:
            {
                ExecuteCast(cast);
                break;
            }
            case IRInstructionCompare compare:
            {
                ExecuteCompare(compare);
                break;
            }
            case IRInstructionRet ret:
            {
                ExecuteRet(ret, out returnValue, out exit);
                break;
            }
            default:
            {
                throw new ArgumentOutOfRangeException(nameof(instr));
            }
        }
    }

    private void ExecuteAlloca(IRInstructionAlloca alloca)
    {
        IRType type = alloca.AllocatedType;
        ulong addr = Allocate(type.Size, type.Alignment);
        IRInterpreterValue value = IRInterpreterValue.FromUInt64Truncated(addr, alloca.Type.Size);
        SetRegister(alloca, value);
    }

    private void ExecuteLoad(IRInstructionLoad load)
    {
        IRInterpreterValue addrValue;
        switch (load.Address)
        {
            case IRInstruction:
            case IRParam:
                addrValue = GetRegister(load.Address);
                break;
            default:
                throw new IRInvalidOperandTypeException(load.Address);
        }

        ulong addr = addrValue.AsUInt64();
        if (!Utils.IsAligned(addr, load.Type.Alignment))
        {
            throw new IRUnalignedAccessException(addr, load.Type);
        }

        ReadOnlySpan<byte> data = ReadMemory(addr, load.Type.Size);
        IRInterpreterValue value = IRInterpreterValue.FromBytes(data);
        SetRegister(load, value);
    }

    private void ExecuteStore(IRInstructionStore store)
    {
        IRInterpreterValue addrValue;
        switch (store.Address)
        {
            case IRInstruction:
            case IRParam:
                addrValue = GetRegister(store.Address);
                break;
            default:
                throw new IRInvalidOperandTypeException(store.Address);
        }

        ulong addr = addrValue.AsUInt64();
        if (!Utils.IsAligned(addr, store.Type.Alignment))
        {
            throw new IRUnalignedAccessException(addr, store.Type);
        }

        IRInterpreterValue value = GetRegister(store.Value);
        WriteMemory(addr, value.AsBytes());
        Debug.Assert(store.Id == -1, "Store instruction must not have a value");
    }

    private void ExecuteUnary(IRInstructionUnary unary)
    {
        int size = unary.Type.Size;

        if (size > 8)
        {
            throw new IRInvalidException($"Size {size} not supported for unary");
        }

        switch (unary.Op)
        {
            case IRUnaryOp.Neg:
            {
                long operand = LoadValueInt64(unary.Value);
                long result = unchecked(-operand);
                IRInterpreterValue value = IRInterpreterValue.FromInt64Truncated(result, size);
                SetRegister(unary, value);
                return;
            }
            case IRUnaryOp.BitNot:
            {
                ulong operand = LoadValueUInt64(unary.Value);
                ulong result = ~operand;
                IRInterpreterValue value = IRInterpreterValue.FromUInt64Truncated(result, size);
                SetRegister(unary, value);
                return;
            }
            case IRUnaryOp.BoolNot:
            {
                IRInterpreterValue raw = LoadValueRaw(unary.Value);
                ulong operand = raw.AsUInt64();
                ulong result = operand ^ 1;
                IRInterpreterValue value = IRInterpreterValue.FromUInt64Truncated(result, size);
                SetRegister(unary, value);
                return;
            }
            case IRUnaryOp.FNeg:
            {
                switch (size)
                {
                    case 4:
                    {
                        float operand = LoadValueFloat(unary.Value);
                        float result = -operand;
                        IRInterpreterValue value = IRInterpreterValue.FromFloat(result);
                        SetRegister(unary, value);
                        return;
                    }
                    case 8:
                    {
                        double operand = LoadValueDouble(unary.Value);
                        double result = -operand;
                        IRInterpreterValue value = IRInterpreterValue.FromDouble(result);
                        SetRegister(unary, value);
                        return;
                    }
                    default:
                    {
                        throw new IRInvalidException($"Size {size} not supported for fneg");
                    }
                }
            }
            default:
                throw new UnreachableException();
        }
    }

    private void ExecuteBinary(IRInstructionBinary binary)
    {
        int size = binary.Type.Size;
        if (size > 8)
        {
            throw new IRInvalidException($"Size {size} not supported for binary");
        }

        switch (binary.Op)
        {
            case IRBinaryOp.Add:
            {
                ulong left = LoadValueUInt64(binary.Left);
                ulong right = LoadValueUInt64(binary.Right);
                ulong result = unchecked(left + right);
                IRInterpreterValue value = IRInterpreterValue.FromUInt64Truncated(result, size);
                SetRegister(binary, value);
                return;
            }
            case IRBinaryOp.Sub:
            {
                ulong left = LoadValueUInt64(binary.Left);
                ulong right = LoadValueUInt64(binary.Right);
                ulong result = unchecked(left - right);
                IRInterpreterValue value = IRInterpreterValue.FromUInt64Truncated(result, size);
                SetRegister(binary, value);
                return;
            }
            case IRBinaryOp.Mul:
            {
                ulong left = LoadValueUInt64(binary.Left);
                ulong right = LoadValueUInt64(binary.Right);
                ulong result = unchecked(left * right);
                IRInterpreterValue value = IRInterpreterValue.FromUInt64Truncated(result, size);
                SetRegister(binary, value);
                return;
            }
            case IRBinaryOp.SDiv:
            {
                long left = LoadValueInt64(binary.Left);
                long right = LoadValueInt64(binary.Right);
                if (right == 0)
                {
                    throw new IRDivisionByZeroException();
                }

                long result = unchecked(left / right);
                IRInterpreterValue value = IRInterpreterValue.FromInt64Truncated(result, size);
                SetRegister(binary, value);
                return;
            }
            case IRBinaryOp.UDiv:
            {
                ulong left = LoadValueUInt64(binary.Left);
                ulong right = LoadValueUInt64(binary.Right);
                if (right == 0)
                {
                    throw new IRDivisionByZeroException();
                }

                ulong result = unchecked(left / right);
                IRInterpreterValue value = IRInterpreterValue.FromUInt64Truncated(result, size);
                SetRegister(binary, value);
                return;
            }
            case IRBinaryOp.SRem:
            {
                long left = LoadValueInt64(binary.Left);
                long right = LoadValueInt64(binary.Right);
                if (right == 0)
                {
                    throw new IRDivisionByZeroException();
                }

                long result = unchecked(left % right);
                IRInterpreterValue value = IRInterpreterValue.FromInt64Truncated(result, size);
                SetRegister(binary, value);
                return;
            }
            case IRBinaryOp.URem:
            {
                ulong left = LoadValueUInt64(binary.Left);
                ulong right = LoadValueUInt64(binary.Right);
                if (right == 0)
                {
                    throw new IRDivisionByZeroException();
                }

                ulong result = unchecked(left % right);
                IRInterpreterValue value = IRInterpreterValue.FromUInt64Truncated(result, size);
                SetRegister(binary, value);
                return;
            }
            case IRBinaryOp.And:
            {
                ulong left = LoadValueUInt64(binary.Left);
                ulong right = LoadValueUInt64(binary.Right);
                ulong result = unchecked(left & right);
                IRInterpreterValue value = IRInterpreterValue.FromUInt64Truncated(result, size);
                SetRegister(binary, value);
                return;
            }
            case IRBinaryOp.Or:
            {
                ulong left = LoadValueUInt64(binary.Left);
                ulong right = LoadValueUInt64(binary.Right);
                ulong result = unchecked(left | right);
                IRInterpreterValue value = IRInterpreterValue.FromUInt64Truncated(result, size);
                SetRegister(binary, value);
                return;
            }
            case IRBinaryOp.Xor:
            {
                ulong left = LoadValueUInt64(binary.Left);
                ulong right = LoadValueUInt64(binary.Right);
                ulong result = unchecked(left ^ right);
                IRInterpreterValue value = IRInterpreterValue.FromUInt64Truncated(result, size);
                SetRegister(binary, value);
                return;
            }
            case IRBinaryOp.ShiftLeft:
            {
                ulong left = LoadValueUInt64(binary.Left);
                ulong right = LoadValueUInt64(binary.Right);
                ulong result;
                if (right > (ulong)size * 8)
                {
                    result = 0;
                }
                else
                {
                    int rightInt = int.CreateChecked(right);
                    result = unchecked(left << rightInt);
                }

                IRInterpreterValue value = IRInterpreterValue.FromUInt64Truncated(result, size);
                SetRegister(binary, value);
                return;
            }
            case IRBinaryOp.LogicalShiftRight:
            {
                ulong left = LoadValueUInt64(binary.Left);
                ulong right = LoadValueUInt64(binary.Right);
                ulong result;
                if (right > (ulong)size * 8)
                {
                    result = 0;
                }
                else
                {
                    int rightInt = int.CreateChecked(right);
                    result = unchecked(left >> rightInt);
                }

                IRInterpreterValue value = IRInterpreterValue.FromUInt64Truncated(result, size);
                SetRegister(binary, value);
                return;
            }
            case IRBinaryOp.ArithmeticShiftRight:
            {
                // TODO: Shitty
                ulong left = LoadValueUInt64(binary.Left);
                ulong right = LoadValueUInt64(binary.Right);
                ulong result;
                bool outside = right > (ulong)size * 8;
                if (outside)
                {
                    result = 0;
                }
                else
                {
                    int rightInt = int.CreateChecked(right);
                    result = unchecked(left >> rightInt);
                }

                int signPos = size * 8 - 1;
                bool sign = ((ulong)(1 << signPos) & left) != 0;
                if (sign)
                {
                    if (outside)
                    {
                        result = (~0UL);
                    }
                    else
                    {
                        int rightInt = int.CreateChecked(right);
                        ulong mask = (~0UL) >> (64 - size * 8);
                        mask = mask >> rightInt << rightInt;
                        result = result | mask;
                    }
                }

                IRInterpreterValue value = IRInterpreterValue.FromUInt64Truncated(result, size);
                SetRegister(binary, value);
                return;
            }
            case IRBinaryOp.FAdd:
            {
                return;
            }
            case IRBinaryOp.FSub:
            {
                return;
            }
            case IRBinaryOp.FMul:
            {
                return;
            }
            case IRBinaryOp.FDiv:
            {
                return;
            }
            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    private void ExecuteCall(IRInstructionCall call)
    {
    }

    private void ExecuteCast(IRInstructionCast cast)
    {
    }

    private void ExecuteCompare(IRInstructionCompare compare)
    {
    }

    private void ExecuteRet(IRInstructionRet ret, out IRInterpreterValue? returnValue, out bool exit)
    {
        exit = true;
        if (ret.Value != null)
        {
            returnValue = GetRegister(ret.Value);
        }
        else
        {
            returnValue = null;
        }
    }

    private IRInterpreterValue LoadValueRaw(IRValue value)
    {
        switch (value)
        {
            case IRConstantFloat constFloat:
                return IRInterpreterValue.FromDouble(constFloat.Value);
            case IRConstantInt constInt:
                return IRInterpreterValue.FromInt128Truncated(constInt.Canonical, value.Type.Size);
            case IRInstruction:
            case IRParam:
            {
                IRInterpreterValue regValue = GetRegister(value);
                return regValue;
            }
            default:
                throw new IRInvalidOperandTypeException(value);
        }
    }

    private long LoadValueInt64(IRValue value)
    {
        switch (value)
        {
            case IRConstantInt constInt:
                return long.CreateChecked(constInt.Canonical);
            case IRInstruction:
            case IRParam:
                IRInterpreterValue regValue = GetRegister(value);
                switch (regValue.Size)
                {
                    // Sign-extend from these types
                    case 1: return regValue.AsInt8();
                    case 2: return regValue.AsInt16();
                    case 4: return regValue.AsInt32();
                    case 8: return regValue.AsInt64();
                    default: throw new IRInvalidOperandTypeException(value);
                }
            default:
                throw new IRInvalidOperandTypeException(value);
        }
    }

    private ulong LoadValueUInt64(IRValue value)
    {
        switch (value)
        {
            case IRConstantInt constInt:
                return ulong.CreateChecked(constInt.Canonical);
            case IRInstruction:
            case IRParam:
                IRInterpreterValue regValue = GetRegister(value);
                switch (regValue.Size)
                {
                    // Zero-extend from these types
                    case 1: return regValue.AsUInt8();
                    case 2: return regValue.AsUInt16();
                    case 4: return regValue.AsUInt32();
                    case 8: return regValue.AsUInt64();
                    default: throw new IRInvalidOperandTypeException(value);
                }
            default:
                throw new IRInvalidOperandTypeException(value);
        }
    }


    private double LoadValueDouble(IRValue value)
    {
        switch (value)
        {
            case IRConstantFloat constFloat:
                return constFloat.Value;
            case IRInstruction:
            case IRParam:
                IRInterpreterValue regValue = GetRegister(value);
                if (regValue.Size != 8)
                {
                    throw new IRInvalidOperandTypeException(value);
                }

                return regValue.AsDouble();
            default:
                throw new IRInvalidOperandTypeException(value);
        }
    }

    private float LoadValueFloat(IRValue value)
    {
        switch (value)
        {
            case IRConstantFloat constFloat:
                return (float)constFloat.Value;
            case IRInstruction:
            case IRParam:
                IRInterpreterValue regValue = GetRegister(value);
                if (regValue.Size != 4)
                {
                    throw new IRInvalidOperandTypeException(value);
                }

                return regValue.AsFloat();
            default:
                throw new IRInvalidOperandTypeException(value);
        }
    }

    private void PushFrame()
    {
        _frameMemoryOffsets.Add(_memory.Count);
        _memory.AddRange(Enumerable.Repeat(GapTag, FrameGapSize));
        _frameRegisters.Add(new List<IRInterpreterValue>());
    }

    private void PopFrame()
    {
        Debug.Assert(_frameRegisters.Count > 0);
        Debug.Assert(_frameMemoryOffsets.Count > 0);
        Debug.Assert(_frameMemoryOffsets[^1] > _memory.Count);

        _frameRegisters.RemoveAt(_frameRegisters.Count - 1);

        int prevSize = _frameMemoryOffsets[^1];
        _frameMemoryOffsets.RemoveAt(_frameMemoryOffsets.Count - 1);
        _memory.RemoveRange(prevSize, _memory.Count - prevSize);
    }

    private void SetRegister(IRValue irValue, IRInterpreterValue value)
    {
        Debug.Assert(irValue.Type.Size == value.Size);

        int id = irValue.Id;

        List<IRInterpreterValue> registers = _frameRegisters[^1];
        if (id >= registers.Count)
        {
            int count = id - registers.Count + 1;
            registers.AddRange(Enumerable.Repeat(IRInterpreterValue.Empty, count));
        }

        if (!registers[id].IsEmpty)
        {
            throw new IRInvalidException($"Register {id} is written twice");
        }

        registers[id] = value;
    }

    private IRInterpreterValue GetRegister(IRValue irValue)
    {
        int id = irValue.Id;

        List<IRInterpreterValue> registers = _frameRegisters[^1];
        if (id >= registers.Count)
        {
            throw new IRInvalidRegisterException(id);
        }

        IRInterpreterValue value = registers[id];
        if (value.IsEmpty)
        {
            throw new IRInvalidException($"Register {id} is empty");
        }

        Debug.Assert(irValue.Type.Size == value.Size);

        return value;
    }

    private ulong Allocate(int size, int align)
    {
        int offset = _memory.Count;
        offset += AllocaGapSize;
        offset = Utils.AlignUp(offset, align);

        // Gap + align
        _memory.AddRange(Enumerable.Repeat(GapTag, offset - _memory.Count));

        // Allocate
        Debug.Assert(_memory.Count == offset);
        Debug.Assert(Utils.IsAligned(_memory.Count, align));
        _memory.AddRange(Enumerable.Repeat(UninitializedTag, size));

        return MemoryStartAddress + (ulong)offset;
    }

    // NOTE: Don't modify the list while using the span!
    private ReadOnlySpan<byte> ReadMemory(ulong addr, int size)
    {
        int index = ToMemoryIndex(addr, size);
        Span<byte> span = CollectionsMarshal.AsSpan(_memory).Slice(index, size);
        return span;
    }

    private void WriteMemory(ulong addr, ReadOnlySpan<byte> data)
    {
        int index = ToMemoryIndex(addr, data.Length);
        data.CopyTo(CollectionsMarshal.AsSpan(_memory).Slice(index, data.Length));
    }

    private int ToMemoryIndex(ulong addr, int size)
    {
        Debug.Assert(size > 0);

        if (addr < MemoryStartAddress)
        {
            throw new IRInvalidMemoryAddressException(addr);
        }

        int begin;
        int end; // exclusive
        try
        {
            checked
            {
                begin = (int)(addr - MemoryStartAddress);
                end = begin + size;
            }
        }
        catch (OverflowException)
        {
            throw new IRInvalidMemoryAddressException(addr);
        }

        if (begin < 0 || end > _memory.Count || begin >= end)
        {
            throw new IRInvalidMemoryAddressException(addr);
        }

        return begin;
    }

    private IRFunction? FindFunction(string name)
    {
        foreach (IRFunction func in _module.Functions)
        {
            if (func.Name == name)
            {
                return func;
            }
        }

        return null;
    }
}