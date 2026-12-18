"""Create deterministic, labelled, fictional South African receipt fixtures."""
import argparse
import json
import random
from datetime import date, timedelta
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter, ImageFont


def money(cents):
    return f"R {cents // 100}.{cents % 100:02d}"


def generate(output):
    output.mkdir(parents=True, exist_ok=True)
    labels = []
    font_dir = Path("/usr/share/fonts/truetype/dejavu")
    rng = random.Random(614025)
    for index in range(30):
        number = index + 1
        group = ("standard", "thermal", "crumpled", "fuel", "mixed-rate")[index // 6]
        af = index % 2 == 1
        vendor = (
            ("Cape Hardware", "Berg Winkel", "River Market", "Kloof Handel", "Coastal Goods", "Dorp Winkel"),
            ("Harbour Deli", "Plaas Winkel", "West Bay Cafe", "Berg Kafee", "Walmer Market", "Kus Winkel"),
            ("Ridge Supplies", "Berg Voorraad", "Green Valley", "Groen Vallei", "West Coast Shop", "Weskus Winkel"),
            ("Harbour Fuel", "Kus Brandstof", "Karoo Fuel", "Berg Brandstof", "Cape Fuel Stop", "Dorp Brandstof"),
            ("Valley Foods", "Vallei Kos", "Coastal Grocer", "Kus Kruideniers", "Garden Foods", "Tuin Kos"),
        )[index // 6][index % 6]
        day = date(2026, 10, 2) + timedelta(days=index)
        vat_number = f"4{191120100 + number:09d}"
        standard = 6000 + 160 * number
        vat = standard * 15 // 100
        zero = (1730 + number * 32) if group == "mixed-rate" else 0
        subtotal = standard + zero
        total = subtotal + vat
        heading = "BELASTINGFAKTUUR" if af else "TAX INVOICE"
        reference = f"ZA-{8270 + number}"
        product = ("Diesel" if af else "Unleaded petrol") if group == "fuel" else (
            "Huishoudelike voorraad" if af else "Household supplies")
        rows = [
            (vendor, ""),
            (heading, ""),
            (("Datum" if af else "Date") + f": {day:%d/%m/%Y}", ""),
            (("Faktuur" if af else "Invoice") + f": {reference}", ""),
            (f'{"BTW-nommer" if af else "VAT number"}: {vat_number}', ""),
            ("", ""),
            (product + (" (15%)" if zero else ""), money(standard)),
        ]
        if zero:
            rows.append(("Brood (0%)" if af else "Bread (0%)", money(zero)))
        rows.extend([
            ("", ""), ("Subtotaal" if af else "Subtotal", money(subtotal)),
            ("BTW 15%" if af else "VAT 15%", money(vat)),
            ("TOTAAL" if af else "TOTAL", money(total)),
            ("", ""), ("SAMPLE / DEMO", ""),
        ])

        paper = (247, 242, 226) if group in ("thermal", "crumpled") else (254, 254, 251)
        image = Image.new("RGB", (700, 88 + len(rows) * 45), paper)
        draw = ImageDraw.Draw(image)
        regular = font_dir / ("DejaVuSansMono.ttf" if group != "standard" else "DejaVuSans.ttf")
        normal = ImageFont.truetype(str(regular), 25 if group == "thermal" else 28)
        title = ImageFont.truetype(str(font_dir / "DejaVuSans-Bold.ttf"), 34)
        for line, (left, right) in enumerate(rows):
            font = title if line == 0 else normal
            y = 32 + 45 * line
            ink = (87, 78, 67) if group == "thermal" else (25, 25, 24)
            draw.text((36, y), left, font=font, fill=ink)
            if right:
                draw.text((664, y), right, font=font, fill=ink, anchor="ra")

        if group == "thermal":
            for _ in range(18):
                y = rng.randrange(image.height)
                draw.line((14, y, 686, y), fill=(221, 214, 199), width=1)
            image = image.resize((510, int(image.height * 510 / 700))).filter(ImageFilter.GaussianBlur(0.4))
        if group == "crumpled":
            overlay = Image.new("RGBA", image.size)
            folds = ImageDraw.Draw(overlay)
            for _ in range(4):
                y = rng.randrange(70, image.height - 70)
                steps = [(x, y + rng.randint(-11, 11)) for x in range(0, 701, 70)]
                folds.line(steps, fill=(46, 40, 30, 55), width=5)
                folds.line([(x, dy + 6) for x, dy in steps], fill=(255, 255, 255, 170), width=3)
            image = Image.alpha_composite(image.convert("RGBA"), overlay).convert("RGB").rotate(
                (-1 if index % 2 else 1) * 2, resample=Image.Resampling.BICUBIC, fillcolor=paper)

        filename = f"sa-{number:02}.jpg"
        image.save(output / filename, quality=57 if group == "thermal" else 89)
        labels.append({
            "file": filename, "group": group, "language": "af" if af else "en", "vendor": vendor,
            "date": day.isoformat(), "totalCents": total, "vatCents": vat, "vatNumber": vat_number,
        })

    (output / "labels.json").write_text(json.dumps(labels, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    generate(parser.parse_args().output)
