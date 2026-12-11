#!/usr/bin/env python3
# GUI Linux Filesystem Explorer for Windows - NBD bridge (runs inside WSL2 as root).
#
# Connects a kernel NBD device (/dev/nbdX) to this process' stdin/stdout.
# The Windows side (LinuxFsExplorer.exe) speaks the NBD *transmission* protocol
# over the wsl.exe stdio pipes and serves the raw sectors of a USB stick, hard
# disk or image file. The Linux kernel then mounts the filesystems on that block
# device with its own (full read/write) drivers: ext2/3/4, btrfs, xfs, f2fs ...
#
# usage: nbd_bridge.py <dev> <size-bytes> <block-size> <ro:0|1>
#        nbd_bridge.py --disconnect <dev>
import os
import socket
import sys
import threading
import fcntl

NBD_SET_SOCK = 0xAB00
NBD_SET_BLKSIZE = 0xAB01
NBD_DO_IT = 0xAB03
NBD_CLEAR_SOCK = 0xAB04
NBD_CLEAR_QUE = 0xAB05
NBD_SET_SIZE_BLOCKS = 0xAB07
NBD_DISCONNECT = 0xAB08
NBD_SET_TIMEOUT = 0xAB09
NBD_SET_FLAGS = 0xAB0A

NBD_FLAG_HAS_FLAGS = 1 << 0
NBD_FLAG_READ_ONLY = 1 << 1
NBD_FLAG_SEND_FLUSH = 1 << 2

CHUNK = 1 << 20


def log(msg):
    sys.stderr.write(msg + "\n")
    sys.stderr.flush()


def write_all(fd, data):
    view = memoryview(data)
    while view:
        n = os.write(fd, view)
        view = view[n:]


def disconnect(dev):
    fd = os.open(dev, os.O_RDWR)
    try:
        fcntl.ioctl(fd, NBD_DISCONNECT)
    finally:
        os.close(fd)


def serve(dev, size, bs, ro):
    kernel_sock, user_sock = socket.socketpair(socket.AF_UNIX, socket.SOCK_STREAM)
    fd = os.open(dev, os.O_RDWR)
    try:
        fcntl.ioctl(fd, NBD_CLEAR_SOCK)
    except OSError:
        pass
    fcntl.ioctl(fd, NBD_SET_BLKSIZE, bs)
    fcntl.ioctl(fd, NBD_SET_SIZE_BLOCKS, size // bs)
    flags = NBD_FLAG_HAS_FLAGS | NBD_FLAG_SEND_FLUSH
    if ro:
        flags |= NBD_FLAG_READ_ONLY
    fcntl.ioctl(fd, NBD_SET_FLAGS, flags)
    fcntl.ioctl(fd, NBD_SET_SOCK, kernel_sock.fileno())

    pid = os.fork()
    if pid == 0:
        # Child: hand the socket to the kernel; blocks until disconnect.
        user_sock.close()
        try:
            fcntl.ioctl(fd, NBD_DO_IT)
        except OSError:
            pass
        for req in (NBD_CLEAR_QUE, NBD_CLEAR_SOCK):
            try:
                fcntl.ioctl(fd, req)
            except OSError:
                pass
        os._exit(0)

    kernel_sock.close()
    log("LFX-NBD-READY")

    def windows_to_kernel():
        try:
            while True:
                buf = os.read(0, CHUNK)
                if not buf:
                    break
                user_sock.sendall(buf)
        except OSError:
            pass
        try:
            user_sock.shutdown(socket.SHUT_WR)
        except OSError:
            pass

    threading.Thread(target=windows_to_kernel, daemon=True).start()

    try:
        while True:
            buf = user_sock.recv(CHUNK)
            if not buf:
                break
            write_all(1, buf)
    except OSError:
        pass

    user_sock.close()
    os.waitpid(pid, 0)
    os.close(fd)
    log("LFX-NBD-EXIT")


def main():
    if len(sys.argv) == 3 and sys.argv[1] == "--disconnect":
        disconnect(sys.argv[2])
        return
    if len(sys.argv) != 5:
        log("usage: nbd_bridge.py <dev> <size> <blocksize> <ro>")
        sys.exit(2)
    serve(sys.argv[1], int(sys.argv[2]), int(sys.argv[3]), sys.argv[4] == "1")


if __name__ == "__main__":
    main()
