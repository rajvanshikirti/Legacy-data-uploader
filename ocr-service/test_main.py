import io
import unittest
from unittest.mock import patch

from fastapi.testclient import TestClient
from PIL import Image

import main


class OcrServiceTests(unittest.TestCase):
    def setUp(self):
        self.client = TestClient(main.app)

    def test_health(self):
        res = self.client.get("/health")
        self.assertEqual(res.status_code, 200)
        self.assertEqual(res.json()["status"], "ok")

    def test_recognize_empty_file_returns_400(self):
        res = self.client.post("/recognize", files={"file": ("empty.png", b"", "image/png")})
        self.assertEqual(res.status_code, 400)

    def test_recognize_applies_exif_orientation_before_ocr(self):
        # Create a 40x20 image with EXIF Orientation=6 (90 deg CW rotation -> upright is 20x40).
        img = Image.new("RGB", (40, 20), color=(255, 255, 255))
        exif = img.getexif()
        exif[274] = 6
        buf = io.BytesIO()
        img.save(buf, format="JPEG", exif=exif)
        buf.seek(0)

        seen_sizes = []

        def fake_predict(path):
            with Image.open(path) as im:
                seen_sizes.append(im.size)
            return [{"rec_texts": ["Operator: Jamie"], "rec_scores": [0.99], "rec_boxes": [[1, 2, 18, 12]]}]

        with patch.object(main.engine, "predict", side_effect=fake_predict):
            res = self.client.post("/recognize", files={"file": ("cam.jpg", buf.read(), "image/jpeg")})

        self.assertEqual(res.status_code, 200)
        body = res.json()
        self.assertEqual(body["pages"], 1)
        self.assertEqual(len(body["regions"]), 1)
        self.assertEqual(body["regions"][0]["text"], "Operator: Jamie")
        self.assertEqual(seen_sizes, [(20, 40)])


if __name__ == "__main__":
    unittest.main()
