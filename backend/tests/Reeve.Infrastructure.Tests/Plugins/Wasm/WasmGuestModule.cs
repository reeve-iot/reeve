using System.Text;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

internal abstract record WasmGuestBehaviour
{
    public sealed record Answer(string Json) : WasmGuestBehaviour;

    public sealed record Spin : WasmGuestBehaviour;

    public sealed record GrowThenAnswer(int Pages, string Json) : WasmGuestBehaviour;
}

internal static class WasmGuestModule
{
    private static readonly byte[] Magic = [0x00, 0x61, 0x73, 0x6D];
    private static readonly byte[] Version = [0x01, 0x00, 0x00, 0x00];

    private const byte FuncType = 0x60;
    private const byte I32 = 0x7F;
    private const byte I64 = 0x7E;
    private const byte VoidBlock = 0x40;
    private const byte ExportFunc = 0x00;
    private const byte ExportMemory = 0x02;
    private const byte ImportFunc = 0x00;

    private const byte Unreachable = 0x00;
    private const byte Block = 0x02;
    private const byte Loop = 0x03;
    private const byte If = 0x04;
    private const byte End = 0x0B;
    private const byte Br = 0x0C;
    private const byte BrIf = 0x0D;
    private const byte Call = 0x10;
    private const byte LocalGet = 0x20;
    private const byte LocalSet = 0x21;
    private const byte I32Load8U = 0x2D;
    private const byte MemoryGrow = 0x40;
    private const byte I32Const = 0x41;
    private const byte I32Eq = 0x46;
    private const byte I32GeU = 0x4F;
    private const byte I32Add = 0x6A;
    private const byte I64Add = 0x7C;
    private const byte I64ExtendI32U = 0xAD;

    private const byte TypeSection = 1;
    private const byte ImportSection = 2;
    private const byte FunctionSection = 3;
    private const byte MemorySection = 5;
    private const byte ExportSection = 7;
    private const byte CodeSection = 10;
    private const byte DataSection = 11;

    private const byte NoMaximum = 0x00;
    private const byte FirstMemory = 0x00;
    private const byte ActiveInFirstMemory = 0x00;
    private const byte ByteAlignment = 0x00;
    private const byte NoOffset = 0x00;

    private const byte BackToLoopStart = 0;
    private const byte OutOfEnclosingBlock = 1;

    private const byte EmitSource = 0;
    private const byte EmitLength = 1;
    private const byte EmitOutput = 2;
    private const byte EmitIndex = 3;

    private const int TypeExport = 0;
    private const int TypeAlloc = 1;
    private const int TypeStore = 2;
    private const int TypeOutputSet = 3;
    private const int TypeEmit = 4;

    private const int FuncAlloc = 0;
    private const int FuncStoreU8 = 1;
    private const int FuncOutputSet = 2;
    private const int FuncEmit = 3;
    private const int FuncDescribe = 4;
    private const int FuncExecute = 5;

    private const int DescribeData = 0;
    private const int ExecuteData = 32 * 1024;

    public const string NoOutputs = """{"outputs":{}}""";

    public static string BlockDescriptor(string blockTypeId) =>
        "{\"schemaVersion\":\"1.0.0\",\"kind\":\"block\",\"workflowBlocks\":[{\"blockTypeId\":\"" + blockTypeId
        + "\",\"displayName\":\"" + blockTypeId + "\",\"inputs\":[],\"outputs\":[],\"isIdempotent\":true}]}";

    public static byte[] Build(WasmGuestBehaviour describe, WasmGuestBehaviour execute)
    {
        var module = new List<byte>(Magic);
        module.AddRange(Version);

        module.AddRange(Section(TypeSection, Vec(
            [FuncType, .. ByteVec(), .. ByteVec(I32)],
            [FuncType, .. ByteVec(I64), .. ByteVec(I64)],
            [FuncType, .. ByteVec(I64, I32), .. ByteVec()],
            [FuncType, .. ByteVec(I64, I64), .. ByteVec()],
            [FuncType, .. ByteVec(I32, I32), .. ByteVec()])));

        module.AddRange(Section(ImportSection, Vec(
            [.. Name("extism:host/env"), .. Name("alloc"), ImportFunc, .. Leb(TypeAlloc)],
            [.. Name("extism:host/env"), .. Name("store_u8"), ImportFunc, .. Leb(TypeStore)],
            [.. Name("extism:host/env"), .. Name("output_set"), ImportFunc, .. Leb(TypeOutputSet)])));

        module.AddRange(Section(FunctionSection, Vec([.. Leb(TypeEmit)], [.. Leb(TypeExport)], [.. Leb(TypeExport)])));

        module.AddRange(Section(MemorySection, Vec([NoMaximum, .. Leb(1)])));

        module.AddRange(Section(ExportSection, Vec(
            [.. Name("describe"), ExportFunc, .. Leb(FuncDescribe)],
            [.. Name("execute"), ExportFunc, .. Leb(FuncExecute)],
            [.. Name("memory"), ExportMemory, FirstMemory])));

        module.AddRange(Section(CodeSection, Vec(
            Body([.. Vec([.. Leb(1), I64], [.. Leb(1), I32])], EmitCode()),
            Body(Vec(), ExportCode(describe, DescribeData)),
            Body(Vec(), ExportCode(execute, ExecuteData)))));

        module.AddRange(Section(DataSection, Vec(
            DataSegment(DescribeData, JsonOf(describe)),
            DataSegment(ExecuteData, JsonOf(execute)))));

        return [.. module];
    }

    private static byte[] EmitCode() =>
    [
        LocalGet, EmitLength, I64ExtendI32U, Call, .. Leb(FuncAlloc), LocalSet, EmitOutput,
        Block, VoidBlock,
        Loop, VoidBlock,
        LocalGet, EmitIndex, LocalGet, EmitLength, I32GeU, BrIf, OutOfEnclosingBlock,
        LocalGet, EmitOutput, LocalGet, EmitIndex, I64ExtendI32U, I64Add,
        LocalGet, EmitSource, LocalGet, EmitIndex, I32Add, I32Load8U, ByteAlignment, NoOffset,
        Call, .. Leb(FuncStoreU8),
        LocalGet, EmitIndex, I32Const, .. Sleb(1), I32Add, LocalSet, EmitIndex,
        Br, BackToLoopStart,
        End,
        End,
        LocalGet, EmitOutput, LocalGet, EmitLength, I64ExtendI32U, Call, .. Leb(FuncOutputSet),
    ];

    private static byte[] ExportCode(WasmGuestBehaviour behaviour, int dataOffset) => behaviour switch
    {
        WasmGuestBehaviour.Spin => [Loop, VoidBlock, Br, BackToLoopStart, End, I32Const, .. Sleb(0)],
        WasmGuestBehaviour.Answer answer => AnswerCode(answer.Json, dataOffset),
        WasmGuestBehaviour.GrowThenAnswer grow =>
        [
            I32Const, .. Sleb(grow.Pages), MemoryGrow, FirstMemory, I32Const, .. Sleb(-1), I32Eq,
            If, VoidBlock, Unreachable, End,
            .. AnswerCode(grow.Json, dataOffset),
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(behaviour)),
    };

    private static byte[] AnswerCode(string json, int dataOffset) =>
    [
        I32Const, .. Sleb(dataOffset), I32Const, .. Sleb(Encoding.UTF8.GetByteCount(json)), Call, .. Leb(FuncEmit),
        I32Const, .. Sleb(0),
    ];

    private static string JsonOf(WasmGuestBehaviour behaviour) => behaviour switch
    {
        WasmGuestBehaviour.Answer answer => answer.Json,
        WasmGuestBehaviour.GrowThenAnswer grow => grow.Json,
        _ => string.Empty,
    };

    private static byte[] DataSegment(int offset, string json) =>
        [ActiveInFirstMemory, I32Const, .. Sleb(offset), End, .. ByteVec(Encoding.UTF8.GetBytes(json))];

    private static byte[] Body(byte[] locals, byte[] code)
    {
        byte[] body = [.. locals, .. code, End];
        return [.. Leb(body.Length), .. body];
    }

    private static byte[] Section(byte id, byte[] content) => [id, .. Leb(content.Length), .. content];

    private static byte[] Name(string name) => ByteVec(Encoding.UTF8.GetBytes(name));

    private static byte[] ByteVec(params byte[] bytes) => [.. Leb(bytes.Length), .. bytes];

    private static byte[] Vec(params byte[][] entries) => [.. Leb(entries.Length), .. entries.SelectMany(entry => entry)];

    private static byte[] Leb(int value)
    {
        var bytes = new List<byte>();
        var remaining = (uint)value;
        do
        {
            var low = (byte)(remaining & 0x7F);
            remaining >>= 7;
            bytes.Add(remaining == 0 ? low : (byte)(low | 0x80));
        }
        while (remaining != 0);

        return [.. bytes];
    }

    private static byte[] Sleb(int value)
    {
        var bytes = new List<byte>();
        while (true)
        {
            var low = (byte)(value & 0x7F);
            value >>= 7;
            var done = (value == 0 && (low & 0x40) == 0) || (value == -1 && (low & 0x40) != 0);
            bytes.Add(done ? low : (byte)(low | 0x80));
            if (done)
            {
                return [.. bytes];
            }
        }
    }
}
