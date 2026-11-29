"""Route Windows Frida through Apple's usbmux service without opening native USB."""

import asyncio
from contextlib import suppress
import os
import plistlib
import struct
import sys
from urllib.parse import urlsplit


async def read_packet(reader):
    header = await reader.readexactly(16)
    length, version, message, tag = struct.unpack("<IIII", header)
    if not 16 <= length <= 16 * 1024 * 1024:
        raise ValueError("Invalid usbmux packet length")
    return version, message, tag, await reader.readexactly(length - 16)


async def write_packet(writer, version, message, tag, payload):
    writer.write(struct.pack("<IIII", len(payload) + 16, version, message, tag) + payload)
    await writer.drain()


async def relay(reader, writer):
    while block := await reader.read(65536):
        writer.write(block)
        await writer.drain()


class FridaUsbmuxBridge:
    def __init__(self, udid, upstream=None):
        self.udid = udid
        self.device_id = udid + "-"
        if upstream is None:
            address = urlsplit("//" + os.environ.get("USBMUXD_SOCKET_ADDRESS", "127.0.0.1:27015"))
            if not address.hostname or not address.port or address.path:
                raise ValueError("Windows USBMUXD_SOCKET_ADDRESS must be host:port")
            upstream = (address.hostname, address.port)
        self.upstream = upstream
        self.connections = set()
        self.server = None

    async def __aenter__(self):
        self.server = await asyncio.start_server(self.accept, "127.0.0.1", 0)
        self.address = f"127.0.0.1:{self.server.sockets[0].getsockname()[1]}"
        return self

    async def __aexit__(self, *arguments):
        self.server.close()
        active = list(self.connections)
        for task in active:
            task.cancel()
        await asyncio.gather(*active, return_exceptions=True)
        await self.server.wait_closed()

    def accept(self, reader, writer):
        task = asyncio.create_task(self.connection(reader, writer))
        self.connections.add(task)
        task.add_done_callback(self.connections.discard)

    def rewrite_serial(self, value):
        if isinstance(value, dict):
            return {key: self.alias_serial(item) if key == "SerialNumber" else self.rewrite_serial(item)
                    for key, item in value.items()}
        if isinstance(value, list):
            return [self.rewrite_serial(item) for item in value]
        return value

    def alias_serial(self, value):
        if isinstance(value, str) and value.replace("-", "").casefold() == self.udid.replace("-", "").casefold():
            return self.device_id
        return value

    async def connection(self, client_reader, client_writer):
        upstream_writer = None
        tasks = []
        responses = {}
        try:
            upstream_reader, upstream_writer = await asyncio.wait_for(asyncio.open_connection(*self.upstream), 10)

            async def requests():
                while True:
                    version, message, tag, payload = await read_packet(client_reader)
                    connect = message == 2
                    if message == 8:
                        value = plistlib.loads(payload)
                        connect = value.get("MessageType") == "Connect"
                        if value.get("PairRecordID") == self.device_id:
                            value["PairRecordID"] = self.udid
                            payload = plistlib.dumps(value)
                    if connect:
                        responses[tag] = asyncio.get_running_loop().create_future()
                    await write_packet(upstream_writer, version, message, tag, payload)
                    if connect:
                        connected = await responses[tag]
                        del responses[tag]
                        if connected:
                            await relay(client_reader, upstream_writer)
                            return

            async def replies():
                while True:
                    version, message, tag, payload = await read_packet(upstream_reader)
                    number = None
                    if message == 8:
                        value = plistlib.loads(payload)
                        number = value.get("Number")
                        payload = plistlib.dumps(self.rewrite_serial(value))
                    elif message == 1:
                        number = struct.unpack("<I", payload)[0]
                    elif message == 4:
                        serial = payload[6:262].split(b"\0", 1)[0].decode("ascii")
                        alias = self.alias_serial(serial)
                        if alias != serial:
                            payload = payload[:6] + alias.encode("ascii").ljust(256, b"\0") + payload[262:]
                    await write_packet(client_writer, version, message, tag, payload)
                    if tag in responses and number is not None:
                        responses[tag].set_result(number == 0)
                        if number == 0:
                            await relay(upstream_reader, client_writer)
                            return

            tasks = [asyncio.create_task(requests()), asyncio.create_task(replies())]
            finished, _ = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
            for task in finished:
                task.result()
        except (asyncio.IncompleteReadError, ConnectionError):
            pass
        except (OSError, ValueError, struct.error) as error:
            print(f"USBMUX bridge: {error}", file=sys.stderr, flush=True)
        finally:
            for task in tasks:
                task.cancel()
            for writer in (client_writer, upstream_writer):
                if writer is not None:
                    writer.close()
            await asyncio.gather(*tasks, return_exceptions=True)
            for writer in (client_writer, upstream_writer):
                if writer is not None:
                    with suppress(ConnectionError):
                        await writer.wait_closed()
