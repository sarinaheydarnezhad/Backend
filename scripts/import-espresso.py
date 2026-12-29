"""Extract one selected Espresso lesson. Input images use the workbook entry number as filename."""
import argparse
import json
from pathlib import Path
from uuid import UUID, uuid5

from openpyxl import load_workbook
from PIL import Image


def extract(workbook, book, lesson, output, pictures):
    sheet = load_workbook(workbook)["Vocabulary"]
    expected = ("کتاب", "درس", "حرف تعریف", "واژه یا عبارت", "معنی فارسی", "مثال ایتالیایی",
                "صفحه PDF", "شماره مدخل / بخش", "مدخل اصلی", "یادداشت")
    if tuple(next(sheet.values)) != expected or sheet._images:
        raise ValueError("Check the workbook columns and embedded images before importing.")
    if pictures and not pictures.is_dir():
        raise ValueError("Missing picture directory.")
    cards = []
    seen = set()
    used = set()
    for row, values in enumerate(sheet.values, 1):
        if values[:2] != (book, lesson):
            continue
        _, _, article, front, back, sentence, page, number, original, note = values
        if any(cell.data_type in ("f", "e") or cell.hyperlink for cell in sheet[row]):
            raise ValueError(f"Check links, formulas or errors in row {row}.")
        if not all(isinstance(value, str) and value.strip() for value in (front, back, sentence, original)):
            raise ValueError(f"Missing vocabulary in row {row}.")
        if not isinstance(number, int) or number < 1 or number in seen or not isinstance(page, int) or page < 1:
            raise ValueError(f"Invalid source reference in row {row}.")
        if article not in (None, "il", "lo", "la", "l'", "i", "gli", "le"):
            raise ValueError(f"Invalid article in row {row}.")
        seen.add(number)
        example = {"sentence": sentence}
        if note:
            example["notes"] = note
        item = {
            "id": str(uuid5(UUID("55a906a3-d4e8-47da-9e97-829e93ff6af1"), f"{book}/{lesson}/{number}")),
            "front": front, "back": back, "article": article, "examples": [example],
            "sourceReference": f"{book} / {lesson} / PDF {page} / {number} / {original}",
        }
        if pictures:
            matches = [p for p in pictures.iterdir() if p.stem == str(number) and p.is_file()]
            if len(matches) != 1:
                raise ValueError(f"Expected one picture for entry {number}.")
            with Image.open(matches[0]) as image:
                if image.format not in ("JPEG", "PNG", "WEBP"):
                    raise ValueError(f"Unsupported image for entry {number}.")
                image.verify()
            used.add(matches[0])
            item["image"] = matches[0].relative_to(output.parent).as_posix()
        cards.append(item)
    if not cards or (pictures and used != set(pictures.iterdir())):
        raise ValueError("Empty lesson or unmatched picture files.")
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(cards, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"{len(cards)} cards, {len(used)} images, {sum(not c['article'] for c in cards)} blank articles")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("workbook", type=Path)
    parser.add_argument("book")
    parser.add_argument("lesson", type=int)
    parser.add_argument("output", type=Path)
    parser.add_argument("--pictures", type=Path)
    extract(**vars(parser.parse_args()))
