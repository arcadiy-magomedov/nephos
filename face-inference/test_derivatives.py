"""Exercise the Native AOT renderer on a disposable loopback-only port."""

import base64
import hashlib
import http.client
import io
import json
import os
import secrets
import struct
import subprocess
import unittest
import urllib.error
import urllib.request
from pathlib import Path

from PIL import Image, ImageCms

ROOT = Path(__file__).resolve().parent
SIZES = (512, 1280, 2560)
BINARY = "application/vnd.nephos.previews.v1+octet-stream"


def encode(image, kind="PNG", **options):
    output = io.BytesIO()
    image.save(output, format=kind, **options)
    return output.getvalue()


@unittest.skipUnless(os.environ.get("NEPHOS_RENDERER_IMAGE"), "Set NEPHOS_RENDERER_IMAGE to the built renderer")
class DerivativeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.key = secrets.token_hex(32)
        container = subprocess.check_output(
            [
                "docker",
                "run",
                "--rm",
                "-d",
                "--read-only",
                "--cap-drop=ALL",
                "--security-opt=no-new-privileges:true",
                "--memory=1536m",
                "--cpus=1",
                "--pids-limit=32",
                "-e",
                "DERIVATIVE_KEY",
                "-p",
                "127.0.0.1::8091",
                os.environ["NEPHOS_RENDERER_IMAGE"],
            ],
            env={**os.environ, "DERIVATIVE_KEY": cls.key},
            text=True,
        ).strip()
        cls.addClassCleanup(subprocess.run, ["docker", "stop", "-t", "3", container], check=True)
        address = subprocess.check_output(["docker", "port", container, "8091/tcp"], text=True).strip()
        cls.url = "http://" + address
        subprocess.run(
            ["curl", "-fsS", "--retry", "5", "--retry-all-errors", "--max-time", "3", cls.url + "/health"], check=True
        )

    def post(self, data, *, path="/v1/render", key=None, accept=BINARY, expected=200):
        request = urllib.request.Request(
            self.url + path,
            data=data,
            headers={"X-Nephos-Service-Key": self.key if key is None else key, "Accept": accept},
        )
        try:
            response = urllib.request.urlopen(request, timeout=55)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            self.assertEqual(expected, response.status)
            if expected != 200:
                return None
            self.assertEqual(accept, response.headers.get_content_type())
            return response.read()

    def render(self, data):
        body = self.post(data)
        digest, width, height, *lengths = struct.unpack_from(">32s5I", body)
        self.assertEqual(hashlib.sha256(data).digest(), digest)
        self.assertEqual(len(body), 52 + sum(lengths))
        offset = 52
        variants = {}
        for side, length in zip(SIZES, lengths, strict=True):
            variants[side] = body[offset : offset + length]
            offset += length
            with Image.open(io.BytesIO(variants[side])) as image:
                image.load()
                self.assertEqual(image.format, "JPEG")
                self.assertEqual(max(image.size), min(side, max(width, height)))
                self.assertFalse(image.getexif())
                self.assertNotIn("icc_profile", image.info)
        return (width, height), variants

    def test_legacy_and_binary_contracts(self):
        exif = Image.Exif()
        exif[270] = "private description"
        exif[274] = 6
        data = encode(Image.new("RGB", (800, 600), "red"), "JPEG", exif=exif)
        dimensions, variants = self.render(data)
        self.assertEqual(dimensions, (600, 800))
        for path in ("/v1/render", "/render"):
            self.post(data, path=path, key="wrong", expected=403)
            result = json.loads(self.post(data, path=path, accept="application/json"))
            self.assertEqual(result["sourceSha256"], hashlib.sha256(data).hexdigest())
            self.assertEqual(dimensions, (result["width"], result["height"]))
            self.assertEqual(variants, {int(k): base64.b64decode(v) for k, v in result["variants"].items()})
        self.post(data, path="/v2/render", expected=403)
        self.post(b"not an image", expected=422)
        self.post(b"", expected=413)

    def test_oversized_inputs_rejected_before_processing(self):
        connection = http.client.HTTPConnection(self.url.removeprefix("http://"), timeout=5)
        try:
            connection.request(
                "POST",
                "/v1/render",
                headers={"X-Nephos-Service-Key": self.key, "Content-Length": str(20 * 1024 * 1024 + 1)},
            )
            self.assertEqual(connection.getresponse().status, 413)
        finally:
            connection.close()
        self.post(encode(Image.new("1", (8001, 8000))), expected=422)

    def test_all_exif_orientations_preserve_corner_colors(self):
        image = Image.new("RGB", (80, 120))
        for box, color in (
            ((0, 0, 40, 60), "red"),
            ((40, 0, 80, 60), "green"),
            ((0, 60, 40, 120), "blue"),
            ((40, 60, 80, 120), "yellow"),
        ):
            image.paste(color, box)
        for orientation, expected in enumerate(("red", "green", "yellow", "blue", "red", "blue", "yellow", "green"), 1):
            with self.subTest(orientation=orientation):
                exif = Image.Exif()
                exif[274] = orientation
                dimensions, variants = self.render(encode(image, "JPEG", exif=exif))
                self.assertEqual(dimensions, (80, 120) if orientation <= 4 else (120, 80))
                with Image.open(io.BytesIO(variants[512])) as preview:
                    color = Image.new("RGB", (1, 1), expected).getpixel((0, 0))
                    for a, b in zip(preview.getpixel((10, 10)), color, strict=True):
                        self.assertAlmostEqual(a, b, delta=5)

    def test_profiles_and_animation(self):
        image = Image.new("RGB", (40, 40), (200, 120, 40))
        profile = ImageCms.ImageCmsProfile(ImageCms.createProfile("sRGB")).tobytes()
        _, variants = self.render(encode(image, icc_profile=profile))
        with Image.open(io.BytesIO(variants[512])) as preview:
            for actual, expected in zip(preview.getpixel((20, 20)), (200, 120, 40), strict=True):
                self.assertAlmostEqual(actual, expected, delta=3)
        self.post(encode(image, icc_profile=b"not a color profile"), expected=422)
        self.render(encode(image, "WEBP"))
        for kind in ("PNG", "WEBP"):
            self.post(encode(image, kind, save_all=True, append_images=[Image.new("RGB", image.size)]), expected=422)

    @unittest.skipUnless((ROOT / "fixtures/heic/obama-2009-48mp.heic").exists(), "Generate HEIC fixtures first")
    def test_heic_policy_and_normalized_dimensions(self):
        fixtures = ROOT / "fixtures/heic"
        self.assertEqual(self.render((fixtures / "obama-2009-48mp.heic").read_bytes())[0], (6048, 8064))
        self.post((fixtures / "obama-2009-multiple.heic").read_bytes(), expected=422)
        single = (fixtures / "obama-2009.heic").read_bytes()
        self.post(single[:8] + b"msf1" + single[12:], expected=422)
        self.post(single + struct.pack(">I4s", 8, b"moov"), expected=422)
        for suffix in ("10bit", "grid", *(f"orientation-{i}" for i in range(1, 9))):
            with self.subTest(suffix=suffix):
                self.assertEqual(self.render((fixtures / f"obama-2009-{suffix}.heic").read_bytes())[0], (470, 640))

    @unittest.skipUnless((ROOT / "fixtures/camera/iphone-12-pro-greyhounds.heic").exists(), "Download camera sample")
    def test_display_p3(self):
        import pillow_heif

        pillow_heif.register_heif_opener()
        data = (ROOT / "fixtures/camera/iphone-12-pro-greyhounds.heic").read_bytes()
        self.assertEqual(self.render(data)[0], (3024, 4032))
        with Image.open(io.BytesIO(data)) as camera:
            profile = camera.info["icc_profile"]
        _, variants = self.render(encode(Image.new("RGB", (40, 40), (200, 120, 40)), icc_profile=profile))
        with Image.open(io.BytesIO(variants[512])) as preview:
            for actual, expected in zip(preview.getpixel((20, 20)), (213, 115, 0), strict=True):
                self.assertAlmostEqual(actual, expected, delta=3)


if __name__ == "__main__":
    unittest.main()
