#include "udp_socket.h"

#ifdef _WIN32
    #ifndef WIN32_LEAN_AND_MEAN
        #define WIN32_LEAN_AND_MEAN
    #endif
    #ifndef NOMINMAX
        #define NOMINMAX
    #endif
    #include <winsock2.h>
    #include <ws2tcpip.h>
#else
    #include <arpa/inet.h>
    #include <cerrno>
    #include <fcntl.h>
    #include <netinet/in.h>
    #include <sys/socket.h>
    #include <unistd.h>
#endif

namespace bci_net
{

int udp_open(uint16_t port)
{
#ifdef _WIN32
    // WSAStartup is reference counted, so it is safe even if Godot already called it.
    WSADATA wsa;
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0)
        return -1;

    SOCKET s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (s == INVALID_SOCKET) { WSACleanup(); return -1; }

    u_long nonblocking = 1;
    ioctlsocket(s, FIONBIO, &nonblocking);

    // 250 Hz × 64 B is small, but use a generous receive buffer to avoid packet loss on frame drops
    int rcvbuf = 256 * 1024;
    setsockopt(s, SOL_SOCKET, SO_RCVBUF, reinterpret_cast<const char *>(&rcvbuf), sizeof(rcvbuf));
#else
    int s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (s < 0) return -1;
    fcntl(s, F_SETFL, fcntl(s, F_GETFL, 0) | O_NONBLOCK);
    int rcvbuf = 256 * 1024;
    setsockopt(s, SOL_SOCKET, SO_RCVBUF, &rcvbuf, sizeof(rcvbuf));
#endif

    sockaddr_in addr{};
    addr.sin_family      = AF_INET;
    addr.sin_port        = htons(port);
    addr.sin_addr.s_addr = htonl(INADDR_ANY);

    if (bind(s, reinterpret_cast<sockaddr *>(&addr), sizeof(addr)) != 0)
    {
#ifdef _WIN32
        closesocket(s);
        WSACleanup();
#else
        close(s);
#endif
        return -1;
    }

    // A Windows SOCKET is a 64-bit type, but real handle values fit in 32 bits.
    return static_cast<int>(s);
}

int udp_recv(int fd, void *buf, int len)
{
#ifdef _WIN32
    int n = recv(static_cast<SOCKET>(fd), static_cast<char *>(buf), len, 0);
    if (n == SOCKET_ERROR)
    {
        const int err = WSAGetLastError();
        // WSAEMSGSIZE: packet larger than 64 bytes (dropped truncated)
        return (err == WSAEWOULDBLOCK || err == WSAEMSGSIZE || err == WSAECONNRESET) ? 0 : -1;
    }
    return n;
#else
    ssize_t n = recv(fd, buf, len, 0);
    if (n < 0)
        return (errno == EAGAIN || errno == EWOULDBLOCK) ? 0 : -1;
    return static_cast<int>(n);
#endif
}

void udp_close(int fd)
{
    if (fd < 0) return;
#ifdef _WIN32
    closesocket(static_cast<SOCKET>(fd));
    WSACleanup();
#else
    close(fd);
#endif
}

} // namespace bci_net
