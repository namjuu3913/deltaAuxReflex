using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>
    /// 논블로킹 UDP 소켓 (Godot PacketPeerUDP 자리). 메인 스레드에서 매 프레임 Poll로 밀린 패킷을 전부 비운다.
    ///   Listen(port)       — 받기 전용 (BCI 상태 5007, OpenDecider 보조 4310)
    ///   Connect(host,port) — 요청/응답 (NIL 4300): 임의 로컬 포트에서 보내고 그 포트로 답을 받음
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
                // Windows: 상대 포트가 닫혀 있을 때 ICMP 때문에 이후 Receive가 예외로 끊기는 것 방지
                const int SIO_UDP_CONNRESET = -1744830452;
                try { u.sock.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { /* 비 Windows */ }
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

        /// <summary>쌓인 패킷을 모두 꺼냄 (없으면 빈 목록).</summary>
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
            if (!u.IsOpen) Debug.LogWarning($"[{who}] UDP {what} 실패 — {u.Error} (다른 프로그램이 쓰는 중?)");
        }
    }
}
