// Detects whether a bound local IPv4 interface is classified as a Public network on Windows.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace HongChuangLink.App.Services;

/// <summary>
/// Detects whether the interface bound to a given local address is classified as
/// a Public network by Windows Network Location Awareness (NLA).
/// Uses the Network List Manager COM API rather than registry heuristics, so the
/// adapter -> profile mapping stays accurate and trim/AOT safe (no dynamic / no
/// Microsoft.CSharp dependency).
/// </summary>
public static class NetworkCategoryDetector
{
    // NLM_NETWORK_CATEGORY_PUBLIC == 0 in the COM enum (the registry representation
    // of the same concept uses 1 for Public, so the two encodings must not be mixed).
    private const int NlmNetworkCategoryPublic = 0;

    public static bool IsBoundInterfacePublic(IPAddress address)
    {
        if (address is null)
        {
            return false;
        }

        if (!OperatingSystem.IsWindows() || IPAddress.IsLoopback(address))
        {
            return false;
        }

        Guid adapterId;
        try
        {
            var nic = FindInterface(address);
            if (nic is null || !Guid.TryParse(nic.Id, out adapterId))
            {
                return false;
            }
        }
        catch (NetworkInformationException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }

        try
        {
            return QueryCategory(adapterId) == NlmNetworkCategoryPublic;
        }
        catch (COMException)
        {
            return false;
        }
        catch (InvalidCastException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static NetworkInterface? FindInterface(IPAddress address)
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(nic => nic.GetIPProperties().UnicastAddresses
                .Any(unicast => address.Equals(unicast.Address)));
    }

    private static int? QueryCategory(Guid adapterId)
    {
        INetworkListManager? manager = null;
        IEnumNetworkConnections? connections = null;
        try
        {
            manager = (INetworkListManager)(object)new NetworkListManagerCoClass();
            manager.GetNetworkConnections(out connections);

            foreach (var connection in EnumerateConnections(connections))
            {
                try
                {
                    connection.get_AdapterId(out var connectionAdapterId);
                    if (connectionAdapterId != adapterId)
                    {
                        continue;
                    }

                    connection.GetNetwork(out var network);
                    try
                    {
                        network.get_Category(out var category);
                        return category;
                    }
                    finally
                    {
                        Release(network);
                    }
                }
                finally
                {
                    Release(connection);
                }
            }

            return null;
        }
        finally
        {
            Release(connections);
            Release(manager);
        }
    }

    private static IEnumerable<INetworkConnection> EnumerateConnections(IEnumNetworkConnections enumerator)
    {
        var buffer = new INetworkConnection[1];
        while (true)
        {
            var hr = enumerator.Next(1, buffer, out var fetched);
            if (hr != 0 || fetched == 0 || buffer[0] is null)
            {
                yield break;
            }

            yield return buffer[0];
            buffer[0] = null!;
        }
    }

    private static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            Marshal.ReleaseComObject(comObject);
        }
    }

    // The Network List Manager interfaces are IDispatch-derived (dual). Each twin
    // interface declares the four IDispatch vtable slots explicitly so the method
    // offsets that follow stay correct, keeping early binding without dynamic.

    [ComImport]
    [Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")]
    private sealed class NetworkListManagerCoClass
    {
    }

    [ComImport]
    [Guid("DCB00C00-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INetworkListManager
    {
        // IDispatch slots.
        void GetTypeInfoCount(out uint pctinfo);
        void GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo);
        void GetIDsOfNames(ref Guid riid, IntPtr rgszNames, uint cNames, uint lcid, IntPtr rgDispId);
        void Invoke(int dispIdMember, ref Guid riid, uint lcid, ushort wFlags, IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr);

        // INetworkListManager slots.
        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool get_IsConnectedToInternet();

        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool get_IsConnected();

        void GetNetworks(int nEnumNetwork, [MarshalAs(UnmanagedType.Interface)] out object ppEnumNetwork);
        void GetNetwork(ref Guid gdNetworkId, [MarshalAs(UnmanagedType.Interface)] out INetwork ppNetwork);
        void GetNetworkConnections([MarshalAs(UnmanagedType.Interface)] out IEnumNetworkConnections ppEnumNetworkConnection);
        void GetNetworkConnection(ref Guid gdNetworkConnectionId, [MarshalAs(UnmanagedType.Interface)] out INetworkConnection ppNetworkConnection);
    }

    [ComImport]
    [Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumNetworkConnections
    {
        [PreserveSig]
        int Next(uint celt, [MarshalAs(UnmanagedType.Interface)] INetworkConnection[]? rgelt, out uint pceltFetched);

        [PreserveSig]
        int Skip(uint celt);

        [PreserveSig]
        int Reset();

        void Clone([MarshalAs(UnmanagedType.Interface)] out IEnumNetworkConnections ppEnum);
    }

    [ComImport]
    [Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INetworkConnection
    {
        // IDispatch slots.
        void GetTypeInfoCount(out uint pctinfo);
        void GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo);
        void GetIDsOfNames(ref Guid riid, IntPtr rgszNames, uint cNames, uint lcid, IntPtr rgDispId);
        void Invoke(int dispIdMember, ref Guid riid, uint lcid, ushort wFlags, IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr);

        // INetworkConnection slots (must mirror netlistmgr.h order exactly).
        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool get_IsConnectedToInternet();

        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool get_IsConnected();

        void GetNetwork([MarshalAs(UnmanagedType.Interface)] out INetwork ppNetwork);
        void get_Connectivity(out int pConnectivity);
        void get_ConnectionId(out Guid pGuidConnectionId);
        void get_AdapterId(out Guid pGuidAdapterId);
    }

    [ComImport]
    [Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INetwork
    {
        // IDispatch slots.
        void GetTypeInfoCount(out uint pctinfo);
        void GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo);
        void GetIDsOfNames(ref Guid riid, IntPtr rgszNames, uint cNames, uint lcid, IntPtr rgDispId);
        void Invoke(int dispIdMember, ref Guid riid, uint lcid, ushort wFlags, IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr);

        // INetwork slots (must mirror netlistmgr.h order exactly up to get_Category).
        void get_Name([MarshalAs(UnmanagedType.BStr)] out string pszNetworkName);
        void put_Name([MarshalAs(UnmanagedType.BStr)] string szNetworkName);
        void get_Description([MarshalAs(UnmanagedType.BStr)] out string pszDescription);
        void put_Description([MarshalAs(UnmanagedType.BStr)] string szDescription);
        void get_NetworkId(out Guid pGuidNetworkId);
        void get_DomainType(out int pDomainType);
        void get_Category(out int pCategory);
    }
}
