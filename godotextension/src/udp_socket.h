#ifndef BCI_UDP_SOCKET_H
#define BCI_UDP_SOCKET_H

// OS 소켓 API 를 감싼 얇은 래퍼.
// <winsock2.h> 는 Windows 매크로(ERROR, min/max 등)가 Godot 헤더와 충돌하므로
// udp_socket.cpp 안에만 가둬 두고, 여기서는 순수 C++ 타입만 노출한다.

#include <cstdint>

namespace bci_net
{

// 0.0.0.0:port 에 non-blocking UDP 소켓을 연다. 실패 시 -1.
int  udp_open(uint16_t port);

// 데이터가 있으면 받은 바이트 수, 없으면 0, 오류면 -1.
int  udp_recv(int fd, void *buf, int len);

void udp_close(int fd);

} // namespace bci_net

#endif // BCI_UDP_SOCKET_H
