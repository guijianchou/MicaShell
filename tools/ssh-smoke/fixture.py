"""Loopback-only SSH protocol fixture; never accesses user SSH configuration."""
import argparse
import asyncio
import json
import os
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
listener = None
connection_count = 0
metric_count = 0
monitor_connection_samples = {}
sftp_root = state_path.parent / "remote-root"
sftp_root.mkdir()
(sftp_root / "welcome.txt").write_text("SFTP fixture\n", encoding="utf-8")
(sftp_root / "slow.bin").write_bytes(b"0123456789abcdef" * 262144)


class SftpServer(asyncssh.SFTPServer):
    async def read(self, file_obj, offset, size):
        if os.fsdecode(file_obj.name).endswith("slow.bin"):
            await asyncio.sleep(0.1)
        return super().read(file_obj, offset, size)

    async def write(self, file_obj, offset, data):
        if "slow-upload" in os.fsdecode(file_obj.name):
            await asyncio.sleep(0.1)
        return super().write(file_obj, offset, data)


class Server(asyncssh.SSHServer):
    def begin_auth(self, username):
        return True

    def password_auth_supported(self):
        return True

    def public_key_auth_supported(self):
        return True

    def validate_password(self, username, password):
        return username in ("smoke", "smoke-early-exit", "smoke-monitor-only", "smoke-monitor-reset") and password == "smoke-password"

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
            else:
                process.stdout.write(b"ECHO " + command + b"\r\n")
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
        "sftpRoot": str(sftp_root),
    }), encoding="utf-8")
    await asyncio.Event().wait()


asyncio.run(main())
