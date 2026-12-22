using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FriendLan;

// A dynamic, soft LAN permit in Amnezia's existing baseline sublayer.
// It neither edits nor deletes Amnezia filters, and does not override Windows Firewall.
public sealed class ScopedLanPermit : IDisposable
{
    private SafeEngine? _engine;
    public ulong[] FilterIds { get; private set; } = [];
    public ScopedLanPermit(string localIp)
    {
        ValidateInterop();
        if (!IPAddress.TryParse(localIp, out var parsed) || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new ArgumentException("IPv4 required.");
        uint address = BinaryPrimitives.ReadUInt32BigEndian(parsed.GetAddressBytes());
        if ((address & 0xFFFF0000) != 0x0ACB0000 || (address & 255) is < 1 or > 254)
            throw new ArgumentException("Only an assigned FriendLan 10.203.x.x address is permitted.");
        var session = new Session { Key = Guid.NewGuid(), Flags = 1, TransactionTimeout = 5000 };
        Check(Native.FwpmEngineOpen0(null, 10, IntPtr.Zero, ref session, out var handle), "Open WFP session");
        _engine = new SafeEngine(handle);
        IntPtr mask = IntPtr.Zero, conditions = IntPtr.Zero, name = IntPtr.Zero;
        bool transaction = false;
        try
        {
            mask = Marshal.AllocHGlobal(8);
            Marshal.WriteInt32(mask, unchecked((int)(address & 0xFFFFFF00)));
            Marshal.WriteInt32(mask, 4, unchecked((int)0xFFFFFF00));
            conditions = Marshal.AllocHGlobal(80);
            var local = new Condition { Key = new("d9ee00de-c1ef-4617-bfe3-ffd8f5a08957"), Match = 0, Value = new Value { Type = 3, Data = address } };
            var remote = new Condition { Key = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045"), Match = 0, Value = new Value { Type = 0x100, Pointer = mask } };
            Marshal.StructureToPtr(local, conditions, false);
            Marshal.StructureToPtr(remote, conditions + 40, false);
            name = Marshal.StringToHGlobalUni("FriendLan scoped LAN compatibility");
            Check(Native.FwpmTransactionBegin0(_engine, 0), "Begin LAN transaction"); transaction = true;
            List<ulong> ids = [];
            foreach (var layer in new[] { new Guid("c38d57d1-05a7-4c33-904f-7fbceee60e82"), new Guid("e1cd9fe7-f4b5-4273-96c0-592e487b8650") })
            {
                var filter = new Filter
                {
                    Key = Guid.NewGuid(), Display = new Display { Name = name },
                    Layer = layer, Sublayer = new("c78056ff-2bc1-4211-aadd-7f358def202d"),
                    Weight = new Value { Type = 1, Data = 1 },
                    ConditionCount = 2, Conditions = conditions,
                    Action = new Action { Type = 0x1002 }
                };
                Check(Native.FwpmFilterAdd0(_engine, ref filter, IntPtr.Zero, out ulong id), "Add scoped LAN permit");
                ids.Add(id);
            }
            Check(Native.FwpmTransactionCommit0(_engine), "Commit LAN transaction"); transaction = false;
            FilterIds = ids.ToArray();
        }
        catch
        {
            if (transaction) Native.FwpmTransactionAbort0(_engine);
            Dispose(); throw;
        }
        finally
        {
            if (mask != IntPtr.Zero) Marshal.FreeHGlobal(mask);
            if (conditions != IntPtr.Zero) Marshal.FreeHGlobal(conditions);
            if (name != IntPtr.Zero) Marshal.FreeHGlobal(name);
        }
    }

    public static void ValidateInterop()
    {
        if (IntPtr.Size != 8 || Marshal.SizeOf<Session>() != 72 || Marshal.SizeOf<Value>() != 16 || Marshal.SizeOf<Condition>() != 40 || Marshal.SizeOf<Filter>() != 200 || Marshal.OffsetOf<Filter>(nameof(Filter.Conditions)).ToInt32() != 120)
            throw new PlatformNotSupportedException("Unexpected Windows x64 WFP ABI.");
    }
    private static void Check(uint code, string operation)
    { if (code != 0) throw new Win32Exception(unchecked((int)code), $"{operation}: 0x{code:X8}"); }
    public void Dispose() { _engine?.Dispose(); _engine = null; }

    [StructLayout(LayoutKind.Sequential)] private struct Display { public IntPtr Name, Description; }
    [StructLayout(LayoutKind.Sequential)] private struct Session
    { public Guid Key; public Display Display; public uint Flags, TransactionTimeout, ProcessId; public IntPtr Sid, Username; public int KernelMode; }
    [StructLayout(LayoutKind.Explicit, Size = 16)] private struct Value
    { [FieldOffset(0)] public uint Type; [FieldOffset(8)] public ulong Data; [FieldOffset(8)] public IntPtr Pointer; }
    [StructLayout(LayoutKind.Sequential)] private struct Condition { public Guid Key; public uint Match; public Value Value; }
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public uint Size; public IntPtr Data; }
    [StructLayout(LayoutKind.Sequential)] private struct Action { public uint Type; public Guid Key; }
    [StructLayout(LayoutKind.Explicit, Size = 16)] private struct Context { [FieldOffset(0)] public ulong Raw; [FieldOffset(0)] public Guid Key; }
    [StructLayout(LayoutKind.Sequential)] private struct Filter
    {
        public Guid Key; public Display Display; public uint Flags; public IntPtr Provider;
        public Blob ProviderData; public Guid Layer, Sublayer; public Value Weight;
        public uint ConditionCount; public IntPtr Conditions; public Action Action;
        public Context Context; public IntPtr Reserved; public ulong Id; public Value EffectiveWeight;
    }
    private sealed class SafeEngine : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeEngine(IntPtr handle) : base(true) { SetHandle(handle); }
        protected override bool ReleaseHandle() => Native.FwpmEngineClose0(handle) == 0;
    }
    private static class Native
    {
        private const string Dll = "fwpuclnt.dll";
        [DllImport(Dll, CharSet = CharSet.Unicode, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern uint FwpmEngineOpen0(string? server, uint authentication, IntPtr identity, ref Session session, out IntPtr handle);
        [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] public static extern uint FwpmEngineClose0(IntPtr handle);
        [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] public static extern uint FwpmTransactionBegin0(SafeEngine handle, uint flags);
        [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] public static extern uint FwpmTransactionCommit0(SafeEngine handle);
        [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] public static extern uint FwpmTransactionAbort0(SafeEngine handle);
        [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] public static extern uint FwpmFilterAdd0(SafeEngine handle, ref Filter filter, IntPtr descriptor, out ulong id);
    }
}
