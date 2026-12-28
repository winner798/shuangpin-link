"""A disposable TLS relay and paired desktop fixture for the installed Android keyboard."""
import base64
import os
import shlex
from pathlib import Path
import ssl
import struct
import subprocess
import sys
import threading
import time
import uuid
import zlib

from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.hkdf import HKDF
from cryptography.hazmat.primitives import hashes

root = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(root))
from server.relay import Relay, Store, credential, digest


def run(work):
    store = Store(work / "image-smoke.sqlite", digest("fixture"))
    owner = store.bootstrap("fixture")["token"]
    peer = store.join(store.create_invite(owner)["invite"])["token"]
    store.set_image_capability(owner, True)
    secret = os.urandom(32)
    domain = b"ime-sync/v3/image"
    def cipher(direction):
        return AESGCM(HKDF(hashes.SHA256(), 32, domain, direction.encode()).derive(secret))
    def aad(sender, event, at, size, index, count):
        return domain + f"\n{sender}\n{event}\n{at}\n{size}\n{index}\n{count}".encode()

    with Relay(("127.0.0.1", 18766), store, work) as server:
        tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        tls.load_cert_chain(work / "cert.pem", work / "key.pem")
        server.socket = tls.wrap_socket(server.socket, server_side=True)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        der = ssl.PEM_cert_to_DER_cert((work / "cert.pem").read_text())
        result_path = "/data/local/tmp/paired-image-" + uuid.uuid4().hex + ".txt"
        args = ["am","instrument","-w","-e","cert",base64.b64encode(der).decode(),
            "-e","token",peer,"-e","key",base64.b64encode(secret).decode(),"io.github.winner798.keyboardpreview/.PairedImageSmoke"]
        shell = shlex.join(args) + " >" + result_path + " 2>&1"
        # A transient adb reconnect must not terminate the on-device instrumentation.
        subprocess.run(["adb","shell","nohup sh -c "+shlex.quote(shell)+" </dev/null >/dev/null 2>&1 &"], check=True)
        def report():
            try:
                result = subprocess.run(["adb","shell","cat",result_path], capture_output=True, text=True, timeout=5)
                return result.stdout if result.returncode == 0 else ""
            except subprocess.TimeoutExpired:
                return ""
        try:
            # Instrumentation restarts the keyboard's process. Rebind it to a real
            # input field and wait for its authenticated clipboard session first.
            end = time.monotonic() + 15
            while "Pairing written to the installed keyboard" not in report():
                if time.monotonic() >= end:
                    raise AssertionError("Android pairing setup was not reached: " + report())
                time.sleep(.5)
            ime = "io.github.winner798.shuangpinlink/com.osfans.trime.ime.core.TrimeInputMethodService"
            subprocess.run(["adb", "shell", "ime", "set", ime], check=True)
            subprocess.run(["adb", "shell", "am start -W --activity-clear-top -n io.github.winner798.keyboardpreview/.PreviewActivity"], check=True)
            end = time.monotonic() + 30
            next_focus = 0
            while time.monotonic() < end:
                if store.set_image_capability(owner, True)["peerEnabled"]:
                    break
                if time.monotonic() >= next_focus:
                    # After instrumentation restarts the IME process, the first
                    # show request can precede the editor being served.
                    subprocess.run(["adb", "shell", "input tap 200 170"], check=True)
                    next_focus = time.monotonic() + 3
                time.sleep(.5)
            else:
                raise AssertionError("Android did not open its paired clipboard session: " + report())
            subprocess.run(["adb", "shell", "am start -W -n io.github.winner798.keyboardpreview/.ImageEditor --ez textOnly true"], check=True)
            end = time.monotonic() + 30
            while time.monotonic() < end:
                with store.database() as db:
                    text_clip = store.read_clip_v2(db, owner, 0)
                if text_clip:
                    break
                time.sleep(.5)
            else:
                raise AssertionError("No Android text reached the desktop while the keyboard was hidden: " + report())
            clip_domain = b"ime-sync/v2/clip"
            clip_key = HKDF(hashes.SHA256(), 32, clip_domain, b"peer-to-owner").derive(secret)
            frame = base64.b64decode(text_clip["envelope"], validate=True)
            tag = clip_domain + f'\npeer\n{text_clip["id"]}\n{text_clip["sentAt"]}'.encode()
            assert AESGCM(clip_key).decrypt(frame[:12], frame[12:], tag) == b"First copied item\nSecond copied item"
            print("Verified the paired desktop can decrypt both items from the marked Android clipboard.", flush=True)
            # Exercise a real browser copy event, including retry after a transient relay failure.
            from server.relay import RequestError
            original = store.put_clip_v2
            rejected = set()
            def reject_once(token, event_id, stamp, envelope):
                if token == peer and not rejected:
                    rejected.add(event_id)
                    raise RequestError(503, "fixture_busy")
                return original(token, event_id, stamp, envelope)
            store.put_clip_v2 = reject_once
            subprocess.run(["adb", "shell", "am start -W --activity-single-top -n io.github.winner798.keyboardpreview/.ImageEditor --ez web true"], check=True)
            for signal in ("Web button ready", "Website copied while hidden"):
                end = time.monotonic() + 15
                while signal not in report():
                    if time.monotonic() >= end:
                        raise AssertionError(signal + " absent: " + report())
                    time.sleep(.15)
                if signal == "Web button ready":
                    time.sleep(.35)
                    subprocess.run(["adb", "shell", "input tap 480 820"], check=True)
            web_clip = store.get_clip(owner, text_clip["revision"], 10, v2=True)
            assert web_clip and web_clip["id"] in rejected, "Expected the same authenticated message on retry"
            frame = base64.b64decode(web_clip["envelope"], validate=True)
            tag = clip_domain + f'\npeer\n{web_clip["id"]}\n{web_clip["sentAt"]}'.encode()
            assert AESGCM(clip_key).decrypt(frame[:12], frame[12:], tag) == b"Web copy 0359"
            print("Desktop decrypted hidden WebView copy after one HTTP 503.", flush=True)
            text_clip = web_clip
            # Return an independently authenticated desktop copy during the same long poll.
            incoming_id = uuid.uuid4().hex
            incoming_at = max(text_clip["sentAt"] + 1, int(time.time() * 1000))
            nonce = os.urandom(12)
            key = HKDF(hashes.SHA256(), 32, clip_domain, b"owner-to-peer").derive(secret)
            aad_text = clip_domain + f"\nowner\n{incoming_id}\n{incoming_at}".encode()
            reply = nonce + AESGCM(key).encrypt(nonce, b"Desktop reply fixture", aad_text)
            start = time.monotonic()
            store.put_clip_v2(owner, incoming_id, incoming_at, base64.b64encode(reply).decode())
            for step in ("Desktop reply reached system clipboard", "Desktop reply preview visible"):
                while step not in report():
                    if time.monotonic() - start > 20:
                        raise AssertionError(step + " timed out: " + report())
                    time.sleep(.1)
                print(step, "observed by", round(1000 * (time.monotonic() - start)), "ms", flush=True)
            subprocess.run(["adb", "shell", "am start -S -W -n io.github.winner798.keyboardpreview/.ImageEditor"], check=True)
            end = time.monotonic() + 80
            while time.monotonic() < end:
                if store.set_image_capability(owner, True)["peerEnabled"]:
                    with store.database() as db:
                        event = store.read_image(db, owner, 0)
                    if event: break
                output = report()
                if "INSTRUMENTATION_CODE" in output:
                    raise AssertionError("Instrumentation ended before an image reached the relay: "+output)
                time.sleep(.6)
            else:
                with store.database() as db:
                    caps = db.execute("SELECT sender,enabled FROM image_capability").fetchall()
                    chunks = db.execute("SELECT COUNT(*) FROM image_chunk").fetchone()[0]
                raise AssertionError(f"No Android image. Capabilities={list(map(tuple,caps))}, chunks={chunks}: "+report())
            assert 262144 < event["size"] < 524288
            plain = bytearray()
            for i in range(2):
                stored = base64.b64decode(store.get_image_chunk(owner, event["id"], i)["envelope"], validate=True)
                plain.extend(cipher("peer-to-owner").decrypt(stored[:12], stored[12:],
                    aad("peer", event["id"], event["sentAt"], event["size"], i, 2)))
            assert plain[:8] == b"\x89PNG\r\n\x1a\n" and len(plain) == event["size"]
            assert struct.unpack_from(">II", plain, 16) == (320, 320)
            length = struct.unpack_from(">I", plain, 33)[0]
            assert plain[37:41] == b"IDAT" and len(zlib.decompress(plain[41:41+length])) == 320 * (1+320*4)
            print("Verified both marked PNG chunks reached the desktop while the keyboard was hidden.", flush=True)
            subprocess.run(["adb", "shell", "am start -W --activity-single-top -n io.github.winner798.keyboardpreview/.ImageEditor --ez paste true"], check=True)
            eid = uuid.uuid4().hex
            stamp = max(event["sentAt"]+1, int(time.time()*1000))
            store.begin_image(owner,eid,stamp,len(plain))
            reads = set()
            original_chunk = store.get_image_chunk
            def record_chunk(token, image_id, index):
                result = original_chunk(token, image_id, index)
                if image_id == eid and token == peer:
                    reads.add(index)
                    print("Android fetched authenticated return chunk", index, flush=True)
                return result
            store.get_image_chunk = record_chunk
            for i in range(2):
                nonce = os.urandom(12)
                block = bytes(plain[i*262144:(i+1)*262144])
                frame = nonce + cipher("owner-to-peer").encrypt(nonce, block, aad("owner",eid,stamp,len(plain),i,2))
                store.put_image_chunk(owner,eid,i,frame)
            print("Verified both upload chunks and returned the image over the emulator's host network.",flush=True)
            end = time.monotonic() + 80
            output = report()
            while "INSTRUMENTATION_CODE" not in output and time.monotonic() < end:
                time.sleep(.7)
                output = report()
            print(output)
            if "Paired Android image upload, receive and rich paste verified" not in output:
                # Disposable synthetic editor only. Save the IME state if the paste target is missing.
                with (Path("dist/android-ui") / "image-failure.png").open("wb") as screen:
                    subprocess.run(["adb", "exec-out", "screencap", "-p"], stdout=screen, timeout=6)
                print(subprocess.run(["adb", "shell", "dumpsys input_method | grep -E 'mInputShown|mShowRequested|mIsInputViewShown'"], capture_output=True, text=True).stdout)
            assert reads == {0, 1}, "Android missed the return image chunks"
            assert "Paired Android image upload, receive and rich paste verified" in output
        finally:
            server.shutdown()

if __name__ == "__main__":
    run(Path(sys.argv[1]))
