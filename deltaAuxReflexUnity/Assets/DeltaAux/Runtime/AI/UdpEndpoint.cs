using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>
    /// Non-blocking UDP socket (the Godot PacketPeerUDP slot). Poll from the main thread every frame drains all queued packets.
    ///   Listen(port)       — receive only (BCI state 5007, OpenDecider aux 4310)
    ///   Connect(host,port) — request/response (NIL 4300): sends from an ephemeral local port and receives replies on it
    /// </summary>
    public sealed class UdpEndpoint : IDisposable
    {
        Socket sock;
        EndPoint remote;
        readonly byte[] buf = new byte[65536];

        public bool IsOpen => sock != null;
        public string Error { get; private set; } = "";

        public static UdpEndpoint Listen(int port, string address = "127.0.0.1")
        {
            var u = new UdpEndpoint();
            try
            {
                u.sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
                u.sock.Bind(new IPEndPoint(IPAddress.Parse(address), port));
            }
            catch (Exception e)
            {
                u.Fail(e);
            }
            return u;
        }

        public static UdpEndpoint Connect(string host, int port)
        {
            var u = new UdpEndpoint();
            try
            {
                u.sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
                var addr = IPAddress.TryParse(host, out var ip) ? ip : Dns.GetHostAddresses(host)[0];
                u.remote = new IPEndPoint(addr, port);
                u.sock.Bind(new IPEndPoint(IPAddress.Any, 0));
                // Windows: prevents later Receive calls from throwing due to ICMP when the remote port is closed
                const int SIO_UDP_CONNRESET = -1744830452;
                try { u.sock.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { /* non-Windows */ }
            }
            catch (Exception e)
            {
                u.Fail(e);
            }
            return u;
        }

        void Fail(Exception e)
        {
            Error = e.Message;
            sock?.Close();
            sock = null;
        }

        public bool Send(byte[] data)
        {
            if (sock == null || remote == null) return false;
            try
            {
                sock.SendTo(data, remote);
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        }

        /// <summary>Dequeues all pending packets (empty list if none).</summary>
        public List<byte[]> Poll()
        {
            var list = new List<byte[]>();
            if (sock == null) return list;
            while (true)
            {
                try
                {
                    if (sock.Available <= 0) break;
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n = sock.ReceiveFrom(buf, ref from);
                    var p = new byte[n];
                    Buffer.BlockCopy(buf, 0, p, 0, n);
                    list.Add(p);
                }
                catch (SocketException)
                {
                    break;
                }
            }
            return list;
        }

        public void Dispose()
        {
            sock?.Close();
            sock = null;
        }

        public static void Warn(string who, string what, UdpEndpoint u)
        {
            if (!u.IsOpen) Debug.LogWarning($"[{who}] UDP {what} failed — {u.Error} (in use by another program?)");
        }
    }
}
