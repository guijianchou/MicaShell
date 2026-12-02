"""Loopback-only SSH protocol fixture; never accesses user SSH configuration."""
import argparse
import asyncio
import json
import os
import posixpath
import stat
import time
from pathlib import Path
import asyncssh

parser = argparse.ArgumentParser()
parser.add_argument("--state", required=True)
args = parser.parse_args()
state_path = Path(args.state)
client_key = asyncssh.generate_private_key("ssh-ed25519")
client_key_path = state_path.parent / "client_key"
client_key_path.write_bytes(client_key.export_private_key("openssh"))
encrypted_key_path = state_path.parent / "client_key_encrypted"
encrypted_key_path.write_bytes(client_key.export_private_key("openssh", passphrase="smoke-key-secret"))
rejected_client_key_path = state_path.parent / "rejected_client_key"
rejected_client_key_path.write_bytes(asyncssh.generate_private_key("ssh-ed25519").export_private_key("openssh"))
listener = None
transport_count = 0
connection_count = 0
metric_count = 0
monitor_connection_samples = {}
banner_connection_count = 0
banner_events_path = state_path.parent / "banner-events.jsonl"


def banner_event(connection_id, event, **details):
    with banner_events_path.open("a", encoding="utf-8") as output:
        output.write(json.dumps({"id": connection_id, "event": event, **details}) + "\n")

# Synthetic POSIX mode metadata lets the Windows-hosted fixture exercise Unix
# permissions over actual SFTP stat/setstat/rename requests.
permission_modes = {}
sftp_root = state_path.parent / "remote-root"
sftp_root.mkdir()
(sftp_root / "welcome.txt").write_text("SFTP fixture\n", encoding="utf-8")
(sftp_root / "slow.bin").write_bytes(b"0123456789abcdef" * 262144)
(sftp_root / "link-target").mkdir()
(sftp_root / "link-target" / "payload.txt").write_text("Symbolic link target must survive\n", encoding="utf-8")
# SFTP-level links keep the fixture portable on Windows without requiring the
# operating system's CreateSymbolicLink privilege. Every client operation still
# crosses actual SSH/SFTP, including REALPATH, LSTAT, READDIR, REMOVE and RENAME.
symbolic_links = {
    b"/link-dir": b"/link-target",
    b"/link-file": b"/link-target/payload.txt",
    b"/link-broken": b"/missing-link-target",
    b"/link-denied": b"/denied-link-target",
}


def link_attrs(target):
    return asyncssh.SFTPAttrs(permissions=stat.S_IFLNK | 0o777, size=len(target),
                             uid=1000, gid=1000, atime=int(time.time()), mtime=int(time.time()))


class SftpServer(asyncssh.SFTPServer):
    def _with_mode(self, path, result):
        attrs = asyncssh.SFTPAttrs.from_local(result)
        if path in permission_modes:
            attrs.permissions = (attrs.permissions & ~0o7777) | permission_modes[path]
        return attrs

    def stat(self, path):
        if path in symbolic_links:
            path = symbolic_links[path]
        if path == b"/denied-link-target":
            raise asyncssh.SFTPPermissionDenied("Fixture denies access to this link target")
        return self._with_mode(path, super().stat(path))

    def lstat(self, path):
        if path in symbolic_links:
            return link_attrs(symbolic_links[path])
        if path == b"/denied-link-target":
            raise asyncssh.SFTPPermissionDenied("Fixture denies access to this link target")
        return self._with_mode(path, super().lstat(path))

    def realpath(self, path):
        path = posixpath.normpath(path)
        for link, target in symbolic_links.items():
            if path == link or path.startswith(link + b"/"):
                return target + path[len(link):]
        return super().realpath(path)

    async def scandir(self, path):
        if path == b"/bulk-upload":
            with (state_path.parent / "bulk-upload-scans.txt").open("a", encoding="ascii") as scans:
                scans.write("READDIR\n")
        async for entry in super().scandir(path):
            entry_path = posixpath.join(path, entry.filename)
            if entry_path in permission_modes:
                entry.attrs.permissions = (entry.attrs.permissions & ~0o7777) | permission_modes[entry_path]
            yield entry
        if path == b"/":
            for link, target in symbolic_links.items():
                yield asyncssh.SFTPName(posixpath.basename(link), attrs=link_attrs(target))

    def rename(self, oldpath, newpath):
        if newpath in symbolic_links or os.path.lexists(self.map_path(newpath)):
            raise asyncssh.SFTPFileAlreadyExists("Fixture rename destination exists")
        if oldpath in symbolic_links:
            symbolic_links[newpath] = symbolic_links.pop(oldpath)
            return None
        return super().rename(oldpath, newpath)

    def setstat(self, path, attrs):
        mode = attrs.permissions
        if mode is not None and path.startswith(b"/.deny-mode-change.bin."):
            raise asyncssh.SFTPPermissionDenied("Fixture denies mode changes on the staging file")
        attrs.permissions = None
        result = super().setstat(path, attrs)
        if mode is not None:
            permission_modes[path] = mode & 0o7777
        return result

    def open(self, path, pflags, attrs):
        if path in permission_modes and pflags & asyncssh.FXF_WRITE and not permission_modes[path] & 0o200:
            raise asyncssh.SFTPPermissionDenied("Fixture file has no owner-write permission")
        return super().open(path, pflags, attrs)

    def posix_rename(self, oldpath, newpath):
        mode = permission_modes.get(oldpath)
        result = super().posix_rename(oldpath, newpath)
        permission_modes.pop(oldpath, None)
        permission_modes.pop(newpath, None)
        if mode is not None:
            permission_modes[newpath] = mode
        return result

    def remove(self, path):
        if path in symbolic_links:
            symbolic_links.pop(path)
            return None
        result = super().remove(path)
        permission_modes.pop(path, None)
        return result

    async def read(self, file_obj, offset, size):
        if os.fsdecode(file_obj.name).endswith("slow.bin"):
            await asyncio.sleep(0.1)
        return super().read(file_obj, offset, size)

    async def write(self, file_obj, offset, data):
        path = b"/" + os.fsencode(Path(os.fsdecode(file_obj.name)).resolve().relative_to(sftp_root.resolve()).as_posix())
        if path.startswith(b"/.drop-upload.bin.") and offset >= 32768:
            self.connection.abort()
            raise asyncssh.SFTPConnectionLost("Fixture disconnected during staging writes")
        if b"/preserve-mode-600.bin" in permission_modes and b"preserve-mode-600.bin" in path:
            if permission_modes.get(path) != 0o600:
                raise asyncssh.SFTPPermissionDenied("Private staging file mode was not applied before writing")
        if "slow-upload" in os.fsdecode(file_obj.name):
            await asyncio.sleep(0.1)
        return super().write(file_obj, offset, data)


class Server(asyncssh.SSHServer):
    def connection_made(self, connection):
        global transport_count
        transport_count += 1
        self.banner_id = None

    def connection_lost(self, error):
        if self.banner_id is not None:
            banner_event(self.banner_id, "connection_closed")

    def begin_auth(self, username):
        global banner_connection_count
        if username == "smoke-large-banner":
            banner_connection_count += 1
            self.banner_id = banner_connection_count
            banner_event(self.banner_id, "connected")
        return True

    def password_auth_supported(self):
        return True

    def public_key_auth_supported(self):
        return True

    def validate_password(self, username, password):
        return username in ("smoke", "smoke-early-exit", "smoke-monitor-only", "smoke-monitor-reset", "smoke-large-banner") and password == "smoke-password"

    def validate_public_key(self, username, key):
        return username == "smoke" and key == client_key.convert_to_public()


async def shell(process):
    global connection_count, metric_count
    if process.command is not None:
        command = process.command
        if isinstance(command, bytes):
            command = command.decode("utf-8")
        if command.startswith("if [ -r /proc/stat ]"):
            metric_count += 1
            n = metric_count
            response = (
                "host=test-host\n"
                "os=Ubuntu 24.04.3 LTS\n"
                "kernel=6.8.0-79-generic\n"
                "arch=x86_64\n"
                "cpumodel=AMD EPYC 7B13\n"
                "cores=8\n"
                "load=0.10 0.20 0.30\n"
                f"uptime={3600 + n * 2}.00\n"
                f"cpu={100*n} 0 {50*n} {850*n} 0 0 0 0\n"
                "memtotal=1048576\n"
                "memavailable=524288\n"
                "swaptotal=2097152\n"
                "swapfree=1572864\n"
                "disk=2097152 1048576\n"
                f"network={100000+n*4096} {50000+n*2048}\n"
            )
            process.stdout.write(response.encode("utf-8"))
            process.exit(0)
            connection = process.channel.get_connection()
            if connection.get_extra_info("username") == "smoke-monitor-reset":
                connection_samples = monitor_connection_samples.get(connection, 0) + 1
                monitor_connection_samples[connection] = connection_samples
                if connection_samples == 2:
                    asyncio.get_running_loop().call_later(0.1, connection.abort)
        else:
            process.stderr.write(b"Unsupported fixture command\n")
            process.exit(127)
        return
    if process.channel.get_connection().get_extra_info("username") == "smoke-large-banner":
        await large_banner_shell(process)
        return
    connection_count += 1
    process.stdout.write(f"SMOKE_READY {connection_count} 你好\r\n".encode("utf-8"))
    if process.channel.get_connection().get_extra_info("username") == "smoke-early-exit":
        process.stdout.write(b"EARLY_GOODBYE\r\n")
        process.exit(0)
        return
    try:
        while True:
            try:
                line = await process.stdin.readline()
            except asyncssh.TerminalSizeChanged:
                continue
            if not line:
                return
            command = line.strip()
            if command == b"__DROP__":
                process.channel.get_connection().abort()
                return
            if command == b"__STOP_SERVER__":
                listener.close()
                process.channel.get_connection().abort()
                await listener.wait_closed()
                return
            if command == b"__EXIT__":
                process.stdout.write(b"GOODBYE\r\n")
                process.exit(0)
                return
            if command == b"__SIZE__":
                cols, rows, _, _ = process.term_size
                process.stdout.write(f"SIZE {cols} {rows}\r\n".encode())
            elif command == b"__TRANSPORT_COUNT__":
                process.stdout.write(f"TOTAL_TRANSPORTS {transport_count} END\r\n".encode())
            elif command == b"__FLOW_BURST__":
                for _ in range(256):
                    process.stdout.write(b"\r" * 32768)
                    await process.stdout.drain()
                process.stdout.write(b"\r\nFLOW_BURST_DONE\r\n")
                await process.stdout.drain()
            else:
                process.stdout.write(b"ECHO " + command + b"\r\n")
    except (asyncssh.Error, ConnectionError):
        pass


async def large_banner_shell(process):
    connection_id = process.channel.get_connection().get_owner().banner_id
    try:
        process.stdout.write(b"LARGE_BANNER_BEGIN\r\n")
        for index in range(128):
            process.stdout.write(b"B" * 32768)
            # Record bytes submitted before drain can block on the SSH receive window.
            if index == 63:
                banner_event(connection_id, "submitted_2mib")
            await process.stdout.drain()
        process.stdout.write(b"\r\nLARGE_BANNER_END\r\n")
        await process.stdout.drain()
        banner_event(connection_id, "banner_sent", bytes=4 * 1024 * 1024)
        while True:
            try:
                command = await process.stdin.readline()
            except asyncssh.TerminalSizeChanged:
                continue
            if not command:
                return
            if command.startswith(b"if command -v tmux") and b"tmux new-session -A" in command:
                process.stdout.write(b"TMUX_BOOTSTRAP_DONE\r\n")
                await process.stdout.drain()
                banner_event(connection_id, "bootstrap_received")
            elif command.strip() == b"__EXIT__":
                process.stdout.write(b"LARGE_BANNER_GOODBYE\r\n")
                process.exit(0)
                return
            else:
                process.stdout.write(b"BANNER_ECHO " + command.strip() + b"\r\n")
                await process.stdout.drain()
    except (asyncssh.Error, ConnectionError):
        pass


def create_sftp_server(channel):
    if channel.get_connection().get_extra_info("username") == "smoke-monitor-only":
        raise asyncssh.SFTPFailure("SFTP is disabled for this monitor-only account")
    return SftpServer(channel, chroot=os.fsencode(sftp_root.resolve()))


async def main():
    global listener
    listener = await asyncssh.create_server(
        Server, "127.0.0.1", 0,
        server_host_keys=[asyncssh.generate_private_key("ssh-ed25519")],
        process_factory=shell, encoding=None,
        sftp_factory=create_sftp_server,
        line_editor=False,
    )
    state_path.write_text(json.dumps({
        "port": listener.get_port(),
        "clientKey": str(client_key_path),
        "encryptedClientKey": str(encrypted_key_path),
        "rejectedClientKey": str(rejected_client_key_path),
        "sftpRoot": str(sftp_root),
    }), encoding="utf-8")
    await asyncio.Event().wait()


asyncio.run(main())
