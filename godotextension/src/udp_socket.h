#ifndef BCI_UDP_SOCKET_H
#define BCI_UDP_SOCKET_H

// Thin wrapper around the OS socket API.
// <winsock2.h> Windows macros (ERROR, min/max, etc.) clash with Godot headers,
// so it is confined to udp_socket.cpp and only plain C++ types are exposed here.

#include <cstdint>

namespace bci_net
{

// Opens a non-blocking UDP socket on 0.0.0.0:port. Returns -1 on failure.
int  udp_open(uint16_t port);

// Bytes received if data is available, 0 if none, -1 on error.
int  udp_recv(int fd, void *buf, int len);

void udp_close(int fd);

} // namespace bci_net

#endif // BCI_UDP_SOCKET_H
