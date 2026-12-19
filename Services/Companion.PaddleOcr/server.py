import io
from importlib.metadata import version
import json
import resource
import signal
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import numpy as np
from PIL import Image
from paddleocr import PaddleOCR

MODELS = ("PP-OCRv5_mobile_det", "latin_PP-OCRv5_mobile_rec")
MODEL_CACHE = Path("/root/.paddlex/official_models")
MODEL_DIR = Path("/app/models")
MAX_BYTES = 5 * 1024 * 1024
MAX_PIXELS = 24_000_000
PROTOCOL_HEADER = "X-Companion-Ocr-Protocol"
PROTOCOL_VERSION = "ppocr-v5-latin-mobile-v1"
ENGINE_VERSION = f"PaddleOCR {version('paddleocr')} / PaddlePaddle {version('paddlepaddle')} / PaddleX {version('paddlex')} / PP-OCRv5 Latin mobile"
REQUEST_WATCHDOG_SECONDS = 90


class OcrServer(ThreadingHTTPServer):
    def __init__(self, address, handler):
        self.connections = threading.BoundedSemaphore(8)
        super().__init__(address, handler)

    def get_request(self):
        connection, address = super().get_request()
        connection.settimeout(5)
        return connection, address

    def process_request(self, request, client_address):
        if not self.connections.acquire(blocking=False):
            self.shutdown_request(request)
            return
        try:
            super().process_request(request, client_address)
        except BaseException:
            self.connections.release()
            raise

    def process_request_thread(self, request, client_address):
        try:
            super().process_request_thread(request, client_address)
        finally:
            self.connections.release()

    def handle_error(self, request, client_address):
        print(f"PaddleOCR request failed ({sys.exc_info()[0].__name__}).", file=sys.stderr)


def build_pipeline(prepare=False):
    model_args = {} if prepare else {
        "text_detection_model_dir": str(MODEL_DIR / MODELS[0]),
        "text_recognition_model_dir": str(MODEL_DIR / MODELS[1]),
    }
    return PaddleOCR(
        text_detection_model_name=MODELS[0],
        text_recognition_model_name=MODELS[1],
        use_doc_orientation_classify=False,
        use_doc_unwarping=False,
        use_textline_orientation=False,
        device="cpu",
        cpu_threads=1,
        enable_mkldnn=False,
        text_det_limit_side_len=960,
        text_det_limit_type="max",
        **model_args,
    )


def serve():
    pipeline = build_pipeline()
    slot = threading.Lock()
    # A native inference hang can outlive the HTTP caller. Let the container restart the process.
    signal.signal(signal.SIGALRM, signal.SIG_DFL)

    class Handler(BaseHTTPRequestHandler):
        # Receipt bytes and recognized text must never go to request or exception logs.
        def log_message(self, *_args):
            pass

        def respond(self, status, body):
            payload = json.dumps(body, allow_nan=False).encode()
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.send_header(PROTOCOL_HEADER, PROTOCOL_VERSION)
            self.send_header("X-Companion-Ocr-Version", ENGINE_VERSION)
            self.end_headers()
            self.wfile.write(payload)

        def do_GET(self):
            if self.path == "/ready":
                self.respond(503 if slot.locked() else 200, {})
            else:
                self.respond(200 if self.path == "/health" else 404, {})

        def do_POST(self):
            if self.path != "/ocr":
                self.respond(404, {})
                return
            try:
                length = int(self.headers.get("Content-Length", "0"))
            except ValueError:
                length = 0
            if length <= 0 or length > MAX_BYTES:
                self.respond(413, {})
                return
            if not slot.acquire(blocking=False):
                self.respond(429, {})
                return
            try:
                signal.setitimer(signal.ITIMER_REAL, REQUEST_WATCHDOG_SECONDS)
                self.connection.settimeout(15)
                payload = self.rfile.read(length)
                if len(payload) != length:
                    self.respond(400, {})
                    return
                start_wall = time.perf_counter()
                start_cpu = time.process_time()
                try:
                    with Image.open(io.BytesIO(payload), formats=("JPEG", "PNG", "WEBP")) as image:
                        if image.width * image.height > MAX_PIXELS:
                            self.respond(413, {})
                            return
                        width, height = image.size
                        pixels = np.asarray(image.convert("RGB"))[:, :, ::-1].copy()
                except (OSError, ValueError, Image.DecompressionBombError):
                    self.respond(400, {})
                    return
                result = pipeline.predict(pixels)[0]
                lines = [
                    {"text": text, "confidence": float(score), "box": [int(point) for point in box]}
                    for text, score, box in zip(result["rec_texts"], result["rec_scores"],
                                                result["rec_boxes"], strict=True)
                    if text.strip()
                ]
                self.respond(200, {
                    "width": width, "height": height, "lines": lines,
                    "cpuMilliseconds": (time.process_time() - start_cpu) * 1000,
                    "wallMilliseconds": (time.perf_counter() - start_wall) * 1000,
                    "peakRssKiB": resource.getrusage(resource.RUSAGE_SELF).ru_maxrss,
                })
            except (BrokenPipeError, ConnectionResetError, TimeoutError):
                pass
            except Exception as failure:
                print(f"PaddleOCR inference failed ({type(failure).__name__}).", file=sys.stderr)
                self.respond(503, {})
            finally:
                signal.setitimer(signal.ITIMER_REAL, 0)
                slot.release()

    OcrServer(("0.0.0.0", 8080), Handler).serve_forever()


if __name__ == "__main__":
    if sys.argv[1:] == ["--prepare-models"]:
        import shutil
        build_pipeline(prepare=True)
        MODEL_DIR.mkdir(exist_ok=True)
        for name in MODELS:
            shutil.move(MODEL_CACHE / name, MODEL_DIR / name)
    else:
        serve()
