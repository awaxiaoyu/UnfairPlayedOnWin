import asyncio
from contextlib import asynccontextmanager
from pathlib import Path
import plistlib
import struct
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "device-agent"))
from frida_usbmux import FridaUsbmuxBridge, read_packet, write_packet


@asynccontextmanager
async def upstream_service(handler):
    finished = asyncio.get_running_loop().create_future()

    async def accept(reader, writer):
        try:
            await handler(reader, writer)
            finished.set_result(None)
        except Exception as error:
            finished.set_exception(error)
        finally:
            writer.close()
            await writer.wait_closed()

    server = await asyncio.start_server(accept, "127.0.0.1", 0)
    async with server:
        yield server.sockets[0].getsockname(), finished
        await asyncio.wait_for(finished, 3)


class UsbmuxTests(unittest.IsolatedAsyncioTestCase):
    udid = "00008140-0002029A3408801C"

    async def test_device_alias_pair_record_mapping_and_other_devices(self):
        pair_record = b"unchanged pairing data: " + self.udid.encode()

        async def upstream(reader, writer):
            version, message, tag, payload = await read_packet(reader)
            self.assertEqual(plistlib.loads(payload)["MessageType"], "ListDevices")
            devices = {"DeviceList": [{"Properties": {"SerialNumber": self.udid}},
                                      {"Properties": {"SerialNumber": "other-device"}}]}
            await write_packet(writer, version, message, tag, plistlib.dumps(devices))
            version, message, tag, payload = await read_packet(reader)
            self.assertEqual(plistlib.loads(payload)["PairRecordID"], self.udid)
            await write_packet(writer, version, message, tag, plistlib.dumps({"PairRecordData": pair_record}))

        async with upstream_service(upstream) as (address, finished), FridaUsbmuxBridge(self.udid, address) as bridge:
            reader, writer = await asyncio.open_connection(*bridge.server.sockets[0].getsockname())
            await write_packet(writer, 1, 8, 1, plistlib.dumps({"MessageType": "ListDevices"}))
            value = plistlib.loads((await read_packet(reader))[3])
            self.assertEqual(value["DeviceList"][0]["Properties"]["SerialNumber"], bridge.device_id)
            self.assertEqual(value["DeviceList"][1]["Properties"]["SerialNumber"], "other-device")
            await write_packet(writer, 1, 8, 2, plistlib.dumps({"MessageType": "ReadPairRecord", "PairRecordID": bridge.device_id}))
            self.assertEqual(plistlib.loads((await read_packet(reader))[3])["PairRecordData"], pair_record)
            writer.close()
            await writer.wait_closed()

    async def test_failed_connect_then_success_switches_to_opaque_bidirectional_stream(self):
        for binary in (False, True):
            with self.subTest(binary=binary):
                opaque = b"\xff" * 16 + bytes(range(256)) * 512

                async def upstream(reader, writer):
                    for result in (3, 0):
                        version, message, tag, payload = await read_packet(reader)
                        self.assertEqual(message, 2 if binary else 8)
                        response = struct.pack("<I", result) if binary else plistlib.dumps({"Number": result})
                        await write_packet(writer, version, 1 if binary else 8, tag, response)
                    self.assertEqual(await reader.readexactly(len(opaque)), opaque)
                    writer.write(opaque[::-1])
                    await writer.drain()

                async with upstream_service(upstream) as (address, finished), FridaUsbmuxBridge(self.udid, address) as bridge:
                    reader, writer = await asyncio.open_connection(*bridge.server.sockets[0].getsockname())
                    for tag, expected in ((1, 3), (2, 0)):
                        payload = struct.pack("<IHH", 42, 1234, 0) if binary else plistlib.dumps({"MessageType": "Connect", "DeviceID": 42, "PortNumber": 1234})
                        await write_packet(writer, 0 if binary else 1, 2 if binary else 8, tag, payload)
                        result = (await read_packet(reader))[3]
                        self.assertEqual(struct.unpack("<I", result)[0] if binary else plistlib.loads(result)["Number"], expected)
                    writer.write(opaque)
                    await writer.drain()
                    self.assertEqual(await asyncio.wait_for(reader.readexactly(len(opaque)), 3), opaque[::-1])
                    writer.close()
                    await writer.wait_closed()

    async def test_listen_binary_notification_and_bridge_exit_close_connection(self):
        async def upstream(reader, writer):
            await read_packet(reader)
            device = struct.pack("<IH", 42, 0x12A8) + self.udid.encode().ljust(256, b"\0") + b"\0" * 6
            await write_packet(writer, 0, 4, 0, device)
            self.assertEqual(await reader.read(), b"")

        async with asyncio.timeout(3), upstream_service(upstream) as (address, finished):
            async with FridaUsbmuxBridge(self.udid, address) as bridge:
                reader, writer = await asyncio.open_connection(*bridge.server.sockets[0].getsockname())
                await write_packet(writer, 0, 3, 1, b"")
                payload = (await read_packet(reader))[3]
                self.assertEqual(payload[6:262].split(b"\0", 1)[0].decode(), bridge.device_id)
            self.assertEqual(await asyncio.wait_for(reader.read(), 3), b"")
            self.assertFalse(bridge.connections)
            writer.close()
            await writer.wait_closed()

    async def test_invalid_packet_length_fails_before_reading_body(self):
        reader = asyncio.StreamReader()
        reader.feed_data(struct.pack("<IIII", 0xFFFFFFFF, 1, 8, 1))
        with self.assertRaisesRegex(ValueError, "packet length"):
            await read_packet(reader)


if __name__ == "__main__":
    unittest.main()
