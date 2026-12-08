using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace OutlandersMultiplayer.Mod.Networking;

// Flat C exports from the Steamworks 1.57 SDK shipped with Outlanders.
internal static class SteamNetworkingApi
{
    private const string Library = "outlanders-steam-api";
    internal const int ResultOk = 1;
    internal const int ResultLimitExceeded = 25;
    internal const int Ready = 100;
    internal const int SendReliableNoNagle = 8 | 1;
    internal const int SendUnreliableNoDelay = 4 | 1;
    internal const int MaxMessageBytes = 512 * 1024;
    private static readonly Lazy<IntPtr> Handle = new(LoadLibrary);

    static SteamNetworkingApi()
    {
        NativeLibrary.SetDllImportResolver(typeof(SteamNetworkingApi).Assembly, Resolve);
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) =>
        libraryName == Library ? Handle.Value : IntPtr.Zero;

    private static IntPtr LoadLibrary()
    {
        var gameDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        return NativeLibrary.Load(Path.Combine(gameDirectory, "Outlanders_Data", "Plugins", "x86_64", "steam_api64.dll"));
    }

    internal enum ConnectionState
    {
        Connecting = 1,
        Connected = 3,
        ClosedByPeer = 4,
        ProblemDetectedLocally = 5
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ConnectionStatusCallback(IntPtr info);

    // Prefix of SteamNetConnectionStatusChangedCallback_t in the Windows x64 SDK.
    [StructLayout(LayoutKind.Explicit)]
    internal struct ConnectionChange
    {
        [FieldOffset(0)] internal uint Connection;
        [FieldOffset(152)] internal uint ListenSocket;
        [FieldOffset(184)] internal ConnectionState State;
        [FieldOffset(188)] internal int EndReason;
    }

    [StructLayout(LayoutKind.Explicit, Size = 136)]
    internal struct Identity
    {
        [FieldOffset(0)] private int _type;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Option
    {
        internal int Key;
        internal int DataType;
        internal IntPtr Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MessageHeader
    {
        internal IntPtr Data;
        internal int Size;
    }

    [DllImport(Library, EntryPoint = "SteamAPI_SteamUser_v023", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr User();

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamUser_BLoggedOn", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool IsLoggedOn(IntPtr user);

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamUser_GetSteamID", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ulong GetSteamId(IntPtr user);

    [DllImport(Library, EntryPoint = "SteamAPI_SteamFriends_v017", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Friends();

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamFriends_GetPersonaName", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr GetPersonaName(IntPtr friends);

    [DllImport(Library, EntryPoint = "SteamAPI_SteamNetworkingSockets_SteamAPI_v012", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Sockets();

    [DllImport(Library, EntryPoint = "SteamAPI_SteamNetworkingUtils_SteamAPI_v004", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Utils();

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamNetworkingUtils_InitRelayNetworkAccess", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void InitRelay(IntPtr utils);

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamNetworkingUtils_GetRelayNetworkStatus", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int GetRelayStatus(IntPtr utils, IntPtr details);

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamNetworkingSockets_InitAuthentication", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int InitAuthentication(IntPtr sockets);

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamNetworkingSockets_GetAuthenticationStatus", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int GetAuthenticationStatus(IntPtr sockets, IntPtr details);

    [DllImport(Library, EntryPoint = "SteamAPI_SteamNetworkingIdentity_SetSteamID64", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void SetSteamId(ref Identity identity, ulong steamId);

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamNetworkingSockets_CreateListenSocketP2P", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint Listen(IntPtr sockets, int virtualPort, int count, ref Option option);

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamNetworkingSockets_ConnectP2P", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint Connect(IntPtr sockets, ref Identity host, int virtualPort, int count, ref Option option);

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamNetworkingSockets_AcceptConnection", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int Accept(IntPtr sockets, uint connection);

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamNetworkingSockets_CloseConnection", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool CloseConnection(IntPtr sockets, uint connection, int reason, IntPtr debug, [MarshalAs(UnmanagedType.I1)] bool linger);

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamNetworkingSockets_CloseListenSocket", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool CloseListener(IntPtr sockets, uint socket);

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamNetworkingSockets_RunCallbacks", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void RunCallbacks(IntPtr sockets);

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamNetworkingSockets_SendMessageToConnection", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int Send(IntPtr sockets, uint connection, byte[] bytes, uint size, int flags, IntPtr messageNumber);

    [DllImport(Library, EntryPoint = "SteamAPI_ISteamNetworkingSockets_ReceiveMessagesOnConnection", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int Receive(IntPtr sockets, uint connection, out IntPtr message, int count);

    [DllImport(Library, EntryPoint = "SteamAPI_SteamNetworkingMessage_t_Release", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ReleaseMessage(IntPtr message);
}
