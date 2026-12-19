"""Generate original Agent Mail Windows Debug mail artwork.

Run from any directory:

    python scripts/development/windows/generate-agent-mail.py

Requires Pillow. The script writes only the Mail app-entry PNGs, StoreLogo PNGs
and the two mail ICO files under DebugAssets. Stable source artwork is untouched.
"""

from __future__ import annotations

import math
import sys
from functools import lru_cache
from pathlib import Path

from PIL import Image, ImageChops, ImageDraw, ImageFilter

ROOT = Path(__file__).resolve().parents[3]
OUTPUT = Path(__file__).resolve().parent / "DebugAssets"
TOP_ASSETS = OUTPUT / "Assets"
MAIL_ASSETS = TOP_ASSETS / "AppEntries" / "MailAssets"

RESAMPLING = getattr(Image, "Resampling", Image)
LANCZOS = RESAMPLING.LANCZOS
BICUBIC = RESAMPLING.BICUBIC

SCALES = (100, 125, 150, 200, 400)
TARGET_SIZES = (16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256)
ICO_SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)

STANDARD_ICON_RATIO = 182 / 256
OPTICAL_TARGET_RATIO = 7 / 8
UNPLATED_ICON_RATIO = 0.96

TILE_STOPS = (
    (0.0, (28, 198, 177)),
    (0.5, (10, 142, 139)),
    (1.0, (4, 74, 91)),
)

WING_LIGHT = (255, 177, 59, 255)
WING_DARK = (233, 91, 16, 255)
ENVELOPE_BODY = (224, 245, 241, 255)
ENVELOPE_FLAP = (255, 255, 255, 255)
ENVELOPE_SEAM = (116, 184, 178, 255)
ENVELOPE_SHADOW = (1, 35, 43, 70)
BADGE_RING = (255, 255, 255, 255)
BADGE_FILL = (255, 196, 44, 255)

ENVELOPE_LEFT = 0.16
ENVELOPE_RIGHT = 0.80
ENVELOPE_TOP = 0.37
ENVELOPE_BOTTOM = 0.77
ENVELOPE_RADIUS = 0.075
FLAP_SHOULDER = 0.47
FLAP_TIP = (0.50, 0.634)

WING_ROOT = (0.46, 0.50)
WING_TIP = (0.865, 0.11)
WING_TRAIL = (0.90, 0.45)
WING_FOLD = (0.67, 0.45)
WING_FACET_LIGHT = (WING_ROOT, WING_TIP, WING_FOLD)
WING_FACET_DARK = (WING_FOLD, WING_TIP, WING_TRAIL, WING_ROOT)


def _round_half_up(value: float) -> int:
    return int(math.floor(value + 0.5))


def _scaled_dimension(base: int, scale: int) -> int:
    return (base * scale + 99) // 100


def _interpolate(stops: tuple[tuple[float, tuple[int, int, int]], ...], t: float) -> tuple[int, int, int]:
    if t <= stops[0][0]:
        return stops[0][1]
    for index in range(1, len(stops)):
        start, start_color = stops[index - 1]
        end, end_color = stops[index]
        if t <= end:
            factor = (t - start) / (end - start)
            return tuple(
                _round_half_up(start_color[channel] + (end_color[channel] - start_color[channel]) * factor)
                for channel in range(3)
            )
    return stops[-1][1]


@lru_cache(maxsize=1)
def _gradient_base() -> Image.Image:
    resolution = 256
    pixels = []
    for y in range(resolution):
        for x in range(resolution):
            t = (x + y) / (2 * (resolution - 1))
            pixels.append(_interpolate(TILE_STOPS, t))
    gradient = Image.new("RGB", (resolution, resolution))
    gradient.putdata(pixels)
    return gradient


def _tile_gradient(size: int) -> Image.Image:
    return _gradient_base().resize((size, size), BICUBIC).convert("RGBA")


def _scaled_points(points: tuple[tuple[float, float], ...], size: int) -> list[tuple[int, int]]:
    return [(round(x * size), round(y * size)) for x, y in points]


def _draw_unread_badge(canvas: Image.Image) -> None:
    size = canvas.width
    center_x = 0.84 * size
    center_y = 0.16 * size
    radius = 0.15 * size
    left = max(0, math.floor(center_x - radius))
    top = max(0, math.floor(center_y - radius))
    right = min(size, math.ceil(center_x + radius))
    bottom = min(size, math.ceil(center_y + radius))
    badge_width = right - left
    badge_height = bottom - top
    if badge_width <= 0 or badge_height <= 0:
        return

    supersample = max(8, min(16, 512 // max(1, max(badge_width, badge_height))))
    layer = Image.new("RGBA", (badge_width * supersample, badge_height * supersample), (0, 0, 0, 0))
    draw = ImageDraw.Draw(layer)
    local_x = (center_x - left) * supersample
    local_y = (center_y - top) * supersample
    local_radius = radius * supersample
    draw.ellipse(
        (
            round(local_x - local_radius),
            round(local_y - local_radius),
            round(local_x + local_radius),
            round(local_y + local_radius),
        ),
        fill=BADGE_RING,
    )
    ring_width = round(max(1.0, 0.032 * size) * supersample)
    inner_radius = local_radius - ring_width
    if inner_radius > 0:
        draw.ellipse(
            (
                round(local_x - inner_radius),
                round(local_y - inner_radius),
                round(local_x + inner_radius),
                round(local_y + inner_radius),
            ),
            fill=BADGE_FILL,
        )

    badge = layer.resize((badge_width, badge_height), LANCZOS)
    canvas.alpha_composite(badge, (left, top))


@lru_cache(maxsize=None)
def _render_tile(tile_px: int) -> Image.Image:
    supersample = max(4, min(16, 1024 // max(1, tile_px)))
    size = tile_px * supersample

    def u(value: float) -> int:
        return round(value * size)

    tile_mask = Image.new("L", (size, size), 0)
    ImageDraw.Draw(tile_mask).rounded_rectangle(
        (0, 0, size - 1, size - 1),
        radius=round(0.215 * size),
        fill=255,
    )
    tile = _tile_gradient(size)
    tile.putalpha(tile_mask)

    wing_layer = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    wing_draw = ImageDraw.Draw(wing_layer)
    wing_draw.polygon(_scaled_points(WING_FACET_LIGHT, size), fill=WING_LIGHT)
    wing_draw.polygon(_scaled_points(WING_FACET_DARK, size), fill=WING_DARK)
    tile = Image.alpha_composite(tile, wing_layer)

    envelope_box = (
        u(ENVELOPE_LEFT),
        u(ENVELOPE_TOP),
        u(ENVELOPE_RIGHT),
        u(ENVELOPE_BOTTOM),
    )
    envelope_radius = round(ENVELOPE_RADIUS * size)

    if tile_px >= 32:
        shadow = Image.new("RGBA", (size, size), (0, 0, 0, 0))
        offset_x = round(0.016 * size)
        offset_y = round(0.026 * size)
        ImageDraw.Draw(shadow).rounded_rectangle(
            (
                envelope_box[0] + offset_x,
                envelope_box[1] + offset_y,
                envelope_box[2] + offset_x,
                envelope_box[3] + offset_y,
            ),
            radius=envelope_radius,
            fill=ENVELOPE_SHADOW,
        )
        shadow = shadow.filter(ImageFilter.GaussianBlur(max(1.0, 0.012 * size)))
        tile = Image.alpha_composite(tile, shadow)

    envelope_layer = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    envelope_draw = ImageDraw.Draw(envelope_layer)
    envelope_draw.rounded_rectangle(envelope_box, radius=envelope_radius, fill=ENVELOPE_BODY)
    overshoot = round(0.02 * size)
    shoulder_y = u(FLAP_SHOULDER)
    flap = (
        (envelope_box[0] - overshoot, envelope_box[1] - overshoot),
        (envelope_box[2] + overshoot, envelope_box[1] - overshoot),
        (envelope_box[2] + overshoot, shoulder_y),
        (u(0.525), u(0.615)),
        (u(FLAP_TIP[0]), u(FLAP_TIP[1])),
        (u(0.475), u(0.615)),
        (envelope_box[0] - overshoot, shoulder_y),
    )
    envelope_draw.polygon(flap, fill=ENVELOPE_FLAP)

    seam_width = max(1, round(max(0.014, 0.9 / max(tile_px, 1)) * size))
    seam = (
        (envelope_box[0] - overshoot, shoulder_y),
        (u(0.475), u(0.618)),
        (u(0.50), u(0.637)),
        (u(0.525), u(0.618)),
        (envelope_box[2] + overshoot, shoulder_y),
    )
    envelope_draw.line(seam, fill=ENVELOPE_SEAM, width=seam_width, joint="curve")

    envelope_mask = Image.new("L", (size, size), 0)
    ImageDraw.Draw(envelope_mask).rounded_rectangle(envelope_box, radius=envelope_radius, fill=255)
    envelope_layer.putalpha(ImageChops.multiply(envelope_layer.getchannel("A"), envelope_mask))
    tile = Image.alpha_composite(tile, envelope_layer)

    return tile.resize((tile_px, tile_px), LANCZOS)


def _place_tile(width: int, height: int, tile: Image.Image) -> Image.Image:
    if tile.width > width or tile.height > height:
        raise ValueError(f"Tile {tile.size} does not fit canvas {(width, height)}")
    canvas = Image.new("RGBA", (width, height), (0, 0, 0, 0))
    canvas.alpha_composite(tile, ((width - tile.width) // 2, (height - tile.height) // 2))
    return canvas


def _save_png(path: Path, image: Image.Image) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    image.save(path, format="PNG", optimize=True)


def _scaled_tile_jobs():
    families = (
        ("SmallTile", 71, 71, 36),
        ("Square150x150Logo", 150, 150, 48),
        ("Wide310x150Logo", 310, 150, 48),
        ("LargeTile", 310, 310, 96),
        ("SplashScreen", 620, 300, 96),
    )
    for name, base_width, base_height, base_icon in families:
        for scale in SCALES:
            yield (
                MAIL_ASSETS / f"{name}.scale-{scale}.png",
                _scaled_dimension(base_width, scale),
                _scaled_dimension(base_height, scale),
                _round_half_up(base_icon * scale / 100),
            )


def _square44_jobs():
    for scale in SCALES:
        canvas_size = _scaled_dimension(44, scale)
        yield (
            MAIL_ASSETS / f"Square44x44Logo.scale-{scale}.png",
            canvas_size,
            canvas_size,
            _round_half_up(canvas_size * STANDARD_ICON_RATIO),
        )

    for size in TARGET_SIZES:
        standard_ratio = STANDARD_ICON_RATIO if size == 256 else OPTICAL_TARGET_RATIO
        yield (
            MAIL_ASSETS / f"Square44x44Logo.targetsize-{size}.png",
            size,
            size,
            _round_half_up(size * standard_ratio),
        )
        unplated_tile = _round_half_up(size * UNPLATED_ICON_RATIO)
        for form in ("altform-unplated", "altform-lightunplated"):
            yield (
                MAIL_ASSETS / f"Square44x44Logo.{form}_targetsize-{size}.png",
                size,
                size,
                unplated_tile,
            )
        if size == 24:
            yield (
                MAIL_ASSETS / "Square44x44Logo.targetsize-24_altform-unplated.png",
                size,
                size,
                unplated_tile,
            )


def _store_logo_jobs():
    for scale in SCALES:
        size = _scaled_dimension(50, scale)
        for directory in (MAIL_ASSETS, TOP_ASSETS):
            yield directory / f"StoreLogo.scale-{scale}.png", size, size, size


def _render_ico_frame(size: int, unread: bool) -> Image.Image:
    if not unread:
        return _render_tile(size)

    tile_px = max(1, _round_half_up(size * 0.78))
    tile = _render_tile(tile_px)
    canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    offset_x = min(max(0, _round_half_up(size * 0.02)), size - tile_px)
    offset_y = min(max(0, _round_half_up(size * 0.20)), size - tile_px)
    canvas.alpha_composite(tile, (offset_x, offset_y))
    _draw_unread_badge(canvas)
    return canvas


def _save_ico(path: Path, unread: bool) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    frames = [_render_ico_frame(size, unread) for size in sorted(ICO_SIZES, reverse=True)]
    frames[0].save(
        path,
        format="ICO",
        sizes=[frame.size for frame in frames],
        append_images=frames[1:],
    )


def main() -> int:
    png_jobs = [*_scaled_tile_jobs(), *_square44_jobs(), *_store_logo_jobs()]
    for destination, width, height, tile_px in png_jobs:
        image = _place_tile(width, height, _render_tile(tile_px))
        _save_png(destination, image)
        print(destination.relative_to(ROOT))

    for filename, unread in (("Wino_Icon.ico", False), ("Wino_Icon_Unread.ico", True)):
        destination = TOP_ASSETS / filename
        _save_ico(destination, unread)
        print(destination.relative_to(ROOT))
    return 0


if __name__ == "__main__":
    sys.exit(main())
