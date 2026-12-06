/*
 * net-block.c — LD_PRELOAD-заглушка «сети нет» для проверки офлайн-пути (G-07).
 *
 * Блокирует любой выход в сеть, кроме петли (loopback) и AF_UNIX:
 *   * connect() к не-loopback адресу → ENETUNREACH
 *   * getaddrinfo() для любого имени, кроме localhost/127.0.0.1/::1 → EAI_FAIL
 *
 * Нужна, чтобы доказать, что генерация конфига с локальным комплектом SRS не
 * делает ни одного сетевого запроса: если бы делала, она бы упала, а не «тихо
 * подождала таймаут». Сборка:
 *     gcc -shared -fPIC -O2 -o net-block.so net-block.c -ldl
 */
#define _GNU_SOURCE
#include <arpa/inet.h>
#include <dlfcn.h>
#include <errno.h>
#include <netdb.h>
#include <netinet/in.h>
#include <string.h>
#include <sys/socket.h>

static int is_local_address(const struct sockaddr *addr)
{
    if (addr == NULL) {
        return 0;
    }
    if (addr->sa_family == AF_INET) {
        const struct sockaddr_in *in4 = (const struct sockaddr_in *)addr;
        return (ntohl(in4->sin_addr.s_addr) >> 24) == 127;
    }
    if (addr->sa_family == AF_INET6) {
        const struct sockaddr_in6 *in6 = (const struct sockaddr_in6 *)addr;
        return IN6_IS_ADDR_LOOPBACK(&in6->sin6_addr) || IN6_IS_ADDR_UNSPECIFIED(&in6->sin6_addr);
    }
    /* AF_UNIX, AF_NETLINK и прочее локальное — не сеть. */
    return 1;
}

int connect(int fd, const struct sockaddr *addr, socklen_t len)
{
    static int (*real_connect)(int, const struct sockaddr *, socklen_t);
    if (real_connect == NULL) {
        real_connect = (int (*)(int, const struct sockaddr *, socklen_t))dlsym(RTLD_NEXT, "connect");
    }
    if (!is_local_address(addr)) {
        errno = ENETUNREACH;
        return -1;
    }
    return real_connect(fd, addr, len);
}

int getaddrinfo(const char *node, const char *service,
                const struct addrinfo *hints, struct addrinfo **res)
{
    static int (*real_getaddrinfo)(const char *, const char *,
                                   const struct addrinfo *, struct addrinfo **);
    if (node != NULL
        && strcmp(node, "localhost") != 0
        && strcmp(node, "127.0.0.1") != 0
        && strcmp(node, "::1") != 0) {
        return EAI_FAIL;
    }
    if (real_getaddrinfo == NULL) {
        real_getaddrinfo = (int (*)(const char *, const char *,
                                    const struct addrinfo *, struct addrinfo **))
            dlsym(RTLD_NEXT, "getaddrinfo");
    }
    return real_getaddrinfo(node, service, hints, res);
}
