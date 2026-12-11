#!/usr/bin/env python3
"""Strict full-frame PNG comparison for UI reference checks."""

import argparse
import sys
from pathlib import Path

from PIL import Image, ImageChops


def load_png(path: Path) -> Image.Image:
    try:
        with Image.open(path) as source:
            if source.format != "PNG":
                raise ValueError("expected a PNG image")
            source.load()
            image = source.convert("RGBA")
    except (OSError, ValueError) as error:
        raise ValueError(f"{path}: {error}") from error
    return image


def pixel_variation(image: Image.Image) -> bool:
    # An entirely transparent bitmap can contain many invisible RGB values.
    black = Image.new("RGB", image.size)
    black.paste(image, mask=image.getchannel("A"))
    return any(low != high for low, high in black.getextrema()) or (
        image.getchannel("A").getextrema()[0] != image.getchannel("A").getextrema()[1]
    )


def save_contact_sheet(reference: Image.Image, actual: Image.Image, mask: Image.Image, path: Path) -> None:
    width, height = reference.size
    sheet = Image.new("RGB", (width * 3, height), "#242424")
    sheet.paste(reference.convert("RGB"), (0, 0))
    sheet.paste(actual.convert("RGB"), (width, 0))
    sheet.paste(Image.new("RGB", reference.size, "#111111"), (width * 2, 0))
    red_highlight = Image.new("RGB", reference.size, "#ff3158")
    sheet.paste(red_highlight, (width * 2, 0), mask)
    path.parent.mkdir(parents=True, exist_ok=True)
    sheet.save(path, format="PNG")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("reference", type=Path)
    parser.add_argument("actual", type=Path)
    parser.add_argument("--diff", type=Path, help="write reference, actual, and changed-pixel mask side by side")
    args = parser.parse_args()

    try:
        reference = load_png(args.reference)
        actual = load_png(args.actual)
        if reference.size != actual.size:
            print(
                f"SIZE MISMATCH reference={reference.width}x{reference.height} "
                f"actual={actual.width}x{actual.height}",
                file=sys.stderr,
            )
            return 2
        if not pixel_variation(reference) or not pixel_variation(actual):
            print("INVALID IMAGE: uniform/blank screenshots cannot pass pixel comparison", file=sys.stderr)
            return 2

        delta = ImageChops.difference(reference, actual)
        channel_maximum, *other_channels = delta.split()
        for band in other_channels:
            channel_maximum = ImageChops.lighter(channel_maximum, band)
        maximum_channel_delta = channel_maximum.getextrema()[1]
        mask = Image.eval(channel_maximum, lambda value: 255 if value else 0)
        changed = mask.histogram()[255]
        total = reference.width * reference.height
        bounds = mask.getbbox()

        if args.diff:
            inputs = {args.reference.resolve(), args.actual.resolve()}
            if args.diff.resolve() in inputs:
                print("DIFF PATH MUST NOT OVERWRITE AN INPUT IMAGE", file=sys.stderr)
                return 2
            save_contact_sheet(reference, actual, mask, args.diff)

        percentage = changed * 100 / total
        if changed == 0:
            print(f"IDENTICAL {reference.width}x{reference.height}; {total:,} pixels compared")
            return 0
        print(
            f"DIFFERENT {changed:,}/{total:,} pixels ({percentage:.6f}%); "
            f"max channel delta={maximum_channel_delta}; bounds={bounds}"
        )
        if args.diff:
            print(f"Diff sheet: {args.diff.resolve()}")
        return 1
    except (ValueError, OSError) as error:
        print(f"ERROR: {error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
