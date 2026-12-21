import hashlib
import http.client
import json
import os
import pathlib
import socket
import subprocess
import tempfile
import time
import unittest


PROJECT = pathlib.Path(__file__).resolve().parent
BROADCAST_ADDRESS = os.environ.get("FF_EMULATOR_TEST_BROADCAST")
ADDRESSES = ["127.0.0.1", os.environ.get("FF_EMULATOR_TEST_IP", "127.0.0.2")]
FILE_NAME = "test.gcode"
FILE_BODY = bytes(range(256)) * 16


def credentials(index=0):
    return {"serialNumber": f"SNADVA5MTEST{index}", "checkCode": "test-code"}


def post(path, index=0, body=None, headers=None):
    if headers is None:
        headers = {"Content-Type": "application/json"}
        body = json.dumps({**credentials(index), **(body or {})})
    connection = http.client.HTTPConnection(ADDRESSES[index], 8898, timeout=3)
    try:
        connection.request("POST", path, body=body, headers=headers)
        response = connection.getresponse()
        if response.status != 200:
            raise AssertionError(f"{path} returned HTTP {response.status}")
        return json.load(response)
    finally:
        connection.close()


def upload(index=0, declared_size=len(FILE_BODY), malformed=False):
    boundary = "pw-test-boundary"
    prefix = (
        f"--{boundary}\r\n"
        f'Content-Disposition: form-data; name="gcodeFile"; filename="{FILE_NAME}"\r\n'
        "Content-Type: application/octet-stream\r\n\r\n"
    ).encode()
    body = prefix + FILE_BODY + f"\r\n--{boundary}--\r\n".encode()
    if malformed:
        body = f"--{boundary}\r\nInvalid multipart header\r\n\r\n--{boundary}--\r\n".encode()
    return post("/uploadGcode", index, body, {
        **credentials(index),
        "Content-Type": f"multipart/form-data; boundary={boundary}",
        "fileSize": str(declared_size),
        "printNow": "false",
        "levelingBeforePrint": "false",
    })


class EmulatorSmokeTest(unittest.TestCase):
    def test_protocol(self):
        subprocess.run(["dotnet", "build", str(PROJECT)], check=True)
        executable = PROJECT / "bin/Debug/net10.0/ProjectWarehouse.FlashForgeEmulator.dll"
        with tempfile.TemporaryDirectory() as temporary:
            config = pathlib.Path(temporary) / "printers.json"
            config.write_text(json.dumps({"printers": [
                {"ip": ADDRESSES[0], **credentials(), "preparationSeconds": 1, "printSeconds": 2},
                {"ip": ADDRESSES[1], **credentials(1), "preparationSeconds": 0, "printSeconds": 1,
                 "responseDelayMs": 50, "uploadBytesPerSecond": 8192, "failUploadAttempts": 1,
                 "dropStartResponses": 1, "errorAtProgress": 0.25},
            ]}), encoding="utf-8")
            with tempfile.TemporaryFile() as logs, subprocess.Popen(
                ["dotnet", str(executable), "--config", str(config)], stdout=logs, stderr=logs
            ) as emulator:
                try:
                    self.wait_for_start(emulator)
                    self.verify_protocol()
                except Exception:
                    logs.seek(0)
                    print(logs.read().decode(errors="replace"))
                    raise
                finally:
                    emulator.terminate()

    def wait_for_start(self, emulator):
        deadline = time.monotonic() + 10
        while time.monotonic() < deadline and emulator.poll() is None:
            try:
                post("/detail", 1)
                return
            except OSError:
                time.sleep(0.1)
        self.fail("Emulator did not start")

    def verify_protocol(self):
        for index, address in enumerate(ADDRESSES):
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
                probe.settimeout(2)
                probe.sendto(b"\0", (address, 48899))
                packet, sender = probe.recvfrom(1024)
                self.assertEqual(sender, (address, 48899))
                self.assertEqual(len(packet), 276)
                self.assertEqual(packet[0x88:0x8a], b"\0\x23")
                serial = packet[0x92:0x112].split(b"\0", 1)[0].decode("ascii")
                self.assertEqual(serial, credentials(index)["serialNumber"])
                probe.settimeout(0.1)
                probe.sendto(b"\x01", (address, 48899))
                with self.assertRaises(TimeoutError):
                    probe.recvfrom(1024)

        if BROADCAST_ADDRESS:
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
                probe.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
                probe.bind((ADDRESSES[1], 0))
                probe.settimeout(2)
                probe.sendto(b"\0", (BROADCAST_ADDRESS, 48899))
                packet, sender = probe.recvfrom(1024)
                self.assertEqual(sender, (ADDRESSES[1], 48899))
                self.assertEqual(packet[0x92:0x112].split(b"\0", 1)[0].decode("ascii"),
                                 credentials(1)["serialNumber"])

        self.assertEqual(post("/detail", body={"checkCode": "wrong"})["code"], 1)
        file_request = {"fileName": FILE_NAME, "levelingBeforePrint": False}
        self.assertEqual(post("/printGcode", body=file_request)["code"], 3)
        self.assertEqual(upload(declared_size=5)["code"], -1)
        self.assertEqual(upload(malformed=True)["code"], -1)
        self.assertEqual(post("/emulator/stats")["files"], [])
        self.assertEqual(upload()["code"], 0)
        self.assertEqual(post("/detail")["detail"]["status"], "ready")
        receipt, = post("/emulator/stats")["files"]
        self.assertGreater(receipt.pop("durationMs"), 0)
        self.assertGreater(receipt.pop("kibibytesPerSecond"), 0)
        self.assertEqual(receipt, {
            "fileName": FILE_NAME,
            "bytes": len(FILE_BODY),
            "sha256": hashlib.sha256(FILE_BODY).hexdigest(),
            "uploadCount": 1,
        })
        self.assertEqual(post("/printGcode", body=file_request)["code"], 0)
        detail = post("/detail")["detail"]
        self.assertEqual((detail["status"], detail["printLayer"], detail["printDuration"]), ("printing", 0, 0))
        self.assertEqual(post("/printGcode", body=file_request)["code"], 2)
        self.control("jobCtl_cmd", "pause")
        self.assertEqual(post("/detail")["detail"]["status"], "pause")
        self.control("jobCtl_cmd", "continue")
        self.wait_for_status("completed", 0)
        self.assertEqual(post("/printGcode", body=file_request)["code"], 2)
        self.control("stateCtrl_cmd", "setClearPlatform")
        self.assertEqual(post("/detail")["detail"]["printFileName"], "")

        self.assertEqual(post("/printGcode", 1, file_request)["code"], 3)
        with self.assertRaises((ConnectionError, http.client.RemoteDisconnected)):
            upload(1)
        self.assertEqual(post("/emulator/stats", 1)["files"], [])
        start = time.monotonic()
        self.assertEqual(upload(1)["code"], 0)
        self.assertGreaterEqual(time.monotonic() - start, 0.5)
        with self.assertRaises((ConnectionError, http.client.RemoteDisconnected)):
            post("/printGcode", 1, file_request)
        detail = self.wait_for_status("error", 1)
        self.assertEqual(detail["printProgress"], 0.25)
        self.assertEqual(detail["printFileName"], FILE_NAME)
        self.control("jobCtl_cmd", "continue", 1)
        self.control("jobCtl_cmd", "cancel", 1)
        self.assertEqual(post("/detail", 1)["detail"]["status"], "cancel")
        stats = post("/emulator/stats", 1)
        self.assertEqual((stats["uploadAttempts"], stats["startCount"]), (2, 1))
        receipt, = stats["files"]
        self.assertGreaterEqual(receipt["durationMs"], 490)
        self.assertLessEqual(receipt["kibibytesPerSecond"], 8.2)

    def control(self, command, action, index=0):
        reply = post("/control", index, {"payload": {"cmd": command, "args": {"action": action}}})
        self.assertEqual(reply["code"], 0)

    def wait_for_status(self, status, index):
        deadline = time.monotonic() + 8
        while time.monotonic() < deadline:
            detail = post("/detail", index)["detail"]
            if detail["status"] == status:
                return detail
            time.sleep(0.1)
        self.fail(f"Printer {index} did not reach {status}")


if __name__ == "__main__":
    unittest.main()
