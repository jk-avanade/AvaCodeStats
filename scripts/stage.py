"""The stage of the showcase video: app windows, a camera, a pointer that clicks, captions, and the encoder.

A Film is directed in order. Every call says what happens next, and the clock moves on by as long as that takes:

    film.say("BURN", "Every quota on one chart")
    film.point("NavBurn")            # the pointer goes to that control
    film.click()
    film.show("burn")                # the window shows the first picture of that clip
    film.look("OvChart")             # the camera moves in while the film goes on
    film.play("burn-hover", 2.4)     # a clip, with the pointer where it was when it was filmed

film.picture(t) then draws any moment on its own, so that several processes can share the work.
"""
import json
import math
import multiprocessing
import os
import subprocess
import tempfile
from functools import lru_cache
from pathlib import Path

import cv2
import imageio_ffmpeg
import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

W, H, FPS = 1920, 1080, 60
MIDDLE = (W / 2, 461)  # of the room above the captions
CAPTION_X, ASIDE_X = 264, 132

INK = (12, 12, 18)
MAGENTA, ORANGE = (206, 5, 105), (255, 88, 0)
PINK_TEXT, ORANGE_TEXT = (255, 70, 150), (255, 130, 40)
WHITE, SOFT, FAINT = (255, 255, 255), (205, 205, 216), (150, 150, 165)
FONTS = "C:/Windows/Fonts/"
BLACK, SEMI, REG, ICONS = "seguibl.ttf", "seguisb.ttf", "segoeui.ttf", "SegoeIcons.ttf"


# ---------- time ----------

def clamp(x, lo=0.0, hi=1.0):
    return max(lo, min(hi, x))


def span(t, a, b):
    return clamp((t - a) / (b - a))


def ease(t):
    t = clamp(t)
    return 4 * t ** 3 if t < 0.5 else 1 - (-2 * t + 2) ** 3 / 2


def ease_out(t):
    return 1 - (1 - clamp(t)) ** 3


def back(t, s=1.4):
    """Goes a little too far and comes back."""
    t = clamp(t) - 1
    return 1 + (s + 1) * t ** 3 + s * t ** 2


def lerp(a, b, t):
    return a + (b - a) * t


class Track:
    """A value over time. Each move starts from wherever the value is by then."""

    def __init__(self, *value):
        self.moves = [(-1.0, 0.0, np.array(value, float), np.array(value, float), ease)]

    def to(self, value, start, seconds=0.0, curve=ease):
        self.moves.append((start, seconds, self.at(start), np.array(value, float), curve))

    def at(self, t):
        start, seconds, a, b, curve = next(m for m in reversed(self.moves) if m[0] <= t or m is self.moves[0])
        return b if t >= start + seconds else self.between(a, b, curve((t - start) / seconds))

    @staticmethod
    def between(a, b, way):
        return a + (b - a) * way


class Eye(Track):
    """The camera: the point of the stage it looks at, and its zoom. On its way in or out one point stays still, as with a real zoom."""

    @staticmethod
    def between(a, b, way):
        zoom = math.exp(lerp(math.log(a[2]), math.log(b[2]), way))
        if abs(a[2] - b[2]) > 1e-3:
            way = (1 / a[2] - 1 / zoom) / (1 / a[2] - 1 / b[2])
        return np.array([lerp(a[0], b[0], way), lerp(a[1], b[1], way), zoom])


# ---------- pictures ----------

class Picture:
    """A picture with see-through parts (premultiplied RGBA), kept in several sizes so that it stays crisp when drawn small."""

    def __init__(self, rgba):
        self.sizes = {0: rgba}
        self.h, self.w = rgba.shape[:2]

    @staticmethod
    def of(image):
        """From a Pillow image, whose colours are not yet multiplied by their opacity."""
        rgba = np.array(image.convert("RGBA"))
        rgba[..., :3] = (rgba[..., :3].astype(np.uint16) * rgba[..., 3:] + 127) // 255
        return Picture(rgba)

    def size(self, level):
        if level not in self.sizes:
            f = 2 ** (-level / 2)
            self.sizes[level] = cv2.resize(self.sizes[0], (max(1, round(self.w * f)), max(1, round(self.h * f))), interpolation=cv2.INTER_AREA)
        return self.sizes[level]

    def draw(self, out, x, y, scale=1.0, alpha=1.0):
        """Puts the top left corner at (x, y), to a fraction of a pixel."""
        if alpha <= 0.004 or scale <= 0.001:
            return
        exact = abs(scale - 1) < 1e-4 and abs(x - round(x)) < 1e-3 and abs(y - round(y)) < 1e-3
        if exact:
            x, y, scale = round(x), round(y), 1
        x0, y0 = max(0, math.floor(x)), max(0, math.floor(y))
        x1, y1 = min(out.shape[1], math.ceil(x + self.w * scale)), min(out.shape[0], math.ceil(y + self.h * scale))
        if x1 <= x0 or y1 <= y0:
            return
        if exact:
            patch = self.sizes[0][y0 - y:y1 - y, x0 - x:x1 - x]
        else:
            level = max(0, math.floor(-2 * math.log2(scale) + 1e-6)) if scale < 1 else 0
            source = self.size(level)
            sx, sy = self.w * scale / source.shape[1], self.h * scale / source.shape[0]
            move = np.float32([[sx, 0, x - x0 + (sx - 1) / 2], [0, sy, y - y0 + (sy - 1) / 2]])
            patch = cv2.warpAffine(source, move, (x1 - x0, y1 - y0), flags=cv2.INTER_LINEAR if scale > 2.5 else cv2.INTER_CUBIC)
        if alpha < 0.996:
            patch = cv2.convertScaleAbs(patch, alpha=alpha)
        lay(out[y0:y1, x0:x1], patch)


def lay(area, patch):
    """Lays a premultiplied RGBA patch on a part of the canvas of the same size."""
    keep = 255 - patch[..., 3]
    if not keep.any():
        area[:] = patch[..., :3]
        return
    area[:] = cv2.add(cv2.multiply(area, cv2.merge([keep, keep, keep]), scale=1 / 255), patch[..., :3])


def tint(area, colour, alpha):
    area[:] = cv2.addWeighted(area, 1 - alpha, np.full_like(area, colour), alpha, 0)


@lru_cache(maxsize=None)
def font(name, size):
    return ImageFont.truetype(FONTS + name, size)


@lru_cache(maxsize=256)
def text(words, face, size, fill=WHITE, tracking=0, shadow=True):
    """A line of text; fill "gradient" runs from pink to orange. Around it is an edge of half its size."""
    f = font(face, size)
    widths = [f.getlength(c) + tracking for c in words] if tracking else [f.getlength(words)]
    pad = size // 2
    mask = Image.new("L", (math.ceil(sum(widths)) + 2 * pad, sum(f.getmetrics()) + 2 * pad), 0)
    d = ImageDraw.Draw(mask)
    x = pad
    for part, width in zip(words if tracking else [words], widths):
        d.text((x, pad), part, font=f, fill=255)
        x += width
    image = Image.new("RGBA", mask.size, (0, 0, 0, 0))
    if shadow:
        image.putalpha(mask.filter(ImageFilter.GaussianBlur(max(2, size / 9))).point(lambda a: a * 0.6))
    if fill == "gradient":
        ramp = Image.linear_gradient("L").rotate(90, expand=True).resize(mask.size)
        colour = Image.composite(Image.new("RGBA", mask.size, ORANGE_TEXT), Image.new("RGBA", mask.size, PINK_TEXT), ramp)
    else:
        colour = Image.new("RGBA", mask.size, fill)
    colour.putalpha(mask)
    image.alpha_composite(colour)
    return Picture.of(image)


def write(out, words, face, size, x, y, fill=WHITE, alpha=1.0, scale=1.0, anchor="left", tracking=0, shadow=True):
    """Writes a line with its vertical middle at y and its left edge, middle or right edge at x."""
    if alpha <= 0.004 or not words:
        return
    line = text(words, face, size, fill, tracking, shadow)
    x -= {"left": size // 2 * scale, "middle": line.w * scale / 2, "right": (line.w - size // 2) * scale}[anchor]
    line.draw(out, x, y - line.h * scale / 2, scale, alpha)


def length(words, face, size, tracking=0):
    return font(face, size).getlength(words) + tracking * len(words)


@lru_cache(maxsize=64)
def panel(w, h, radius, fill, edge=None, edge_width=2):
    """A rounded box, drawn at four times its size for smooth corners."""
    big = Image.new("RGBA", (w * 4, h * 4), (0, 0, 0, 0))
    ImageDraw.Draw(big).rounded_rectangle((0, 0, w * 4 - 1, h * 4 - 1), radius * 4, fill=fill, outline=edge, width=edge_width * 4 if edge else 0)
    return Picture.of(big.resize((w, h), Image.LANCZOS))


@lru_cache(maxsize=64)
def shadow(w, h, blur=36, strength=0.72):
    """The soft shadow of a w by h box at a quarter of its size, with an edge of three blurs around it."""
    edge = 3 * blur
    mask = Image.new("L", ((w + 2 * edge) // 4, (h + 2 * edge) // 4), 0)
    ImageDraw.Draw(mask).rounded_rectangle((edge / 4, edge / 4, (edge + w) / 4, (edge + h) / 4), 6, fill=int(255 * strength))
    image = Image.new("RGBA", mask.size, (0, 0, 0, 0))
    image.putalpha(mask.filter(ImageFilter.GaussianBlur(blur / 4)))
    return Picture.of(image), edge


def cast(out, x, y, w, h, scale=1.0, alpha=1.0, blur=36):
    """Draws the shadow of a box: w by h, drawn at scale with its corner at (x, y)."""
    soft, edge = shadow(round(w), round(h), blur)
    soft.draw(out, x - edge * scale, y - (edge - blur * 0.5) * scale, 4 * scale, alpha)


@lru_cache(maxsize=1)
def backdrop():
    """Ink with a magenta and an orange glow. Finer than 8 bits can show, so it is dithered: no bands."""
    small = Image.new("RGB", (240, 135), INK)
    d = ImageDraw.Draw(small, "RGBA")
    d.ellipse((-70, -75, 95, 65), fill=MAGENTA + (120,))
    d.ellipse((150, 70, 310, 205), fill=ORANGE + (100,))
    d.ellipse((70, 100, 170, 175), fill=(98, 80, 214, 55))
    soft = np.asarray(small.filter(ImageFilter.GaussianBlur(22)), np.float32)
    big = cv2.GaussianBlur(cv2.resize(soft, (W, H), interpolation=cv2.INTER_CUBIC), (0, 0), 12)
    noise = np.random.default_rng(1).random((H, W, 1), np.float32)
    return np.clip(np.floor(big + noise), 0, 255).astype(np.uint8)


# ---------- the app's windows ----------

BAR = 32  # height of a title bar, DIPs


@lru_cache(maxsize=16)
def title_bar(width, base, scale):
    dark = sum(base) < 380
    bar = Image.new("RGB", (width, round(BAR * scale)), base)
    d = ImageDraw.Draw(bar)
    ink = (255, 255, 255) if dark else (26, 26, 26)
    d.text((38 * scale, BAR * scale / 2), "AvaCodeStats", font=font(REG, round(12 * scale)), fill=ink, anchor="lm")
    for i, glyph in enumerate("\ue921\ue922\ue8bb"):  # minimise, maximise, close
        d.text((width - (23 + 46 * (2 - i)) * scale, BAR * scale / 2), glyph, font=font(ICONS, round(10 * scale)), fill=ink, anchor="mm")
    return np.asarray(bar)


@lru_cache(maxsize=8)
def corner(radius):
    """The top left corner of a rounded window: how much of each pixel is inside it, and how much is its edge."""
    s = 8
    inside, edge = Image.new("L", (radius * s,) * 2, 0), Image.new("L", (radius * s,) * 2, 0)
    ImageDraw.Draw(inside).ellipse((0, 0, 2 * radius * s, 2 * radius * s), fill=255)
    ImageDraw.Draw(edge).ellipse((0, 0, 2 * radius * s, 2 * radius * s), outline=255, width=2 * s)
    return [np.asarray(m.resize((radius, radius), Image.BOX), np.float32)[..., None] / 255 for m in (inside, edge)]


def as_window(rgb, scale, bar, icon=None):
    """Gives the picture of a window its title bar, a thin edge and round corners, which Windows draws. icon: where its icon is."""
    base = tuple(int(c) for c in rgb[3, 3])
    if bar:
        top = title_bar(rgb.shape[1], base, scale).copy()
        if icon:
            x, y, w, h = (round(v * scale) for v in icon)
            size, left = round(16 * scale), round(12 * scale)
            up = (top.shape[0] - size) // 2
            top[up:up + size, left:left + size] = cv2.resize(rgb[y:y + h, x:x + w], (size, size), interpolation=cv2.INTER_AREA)
        rgb = np.vstack([top, rgb])
    h, w = rgb.shape[:2]
    out = np.dstack([rgb, np.full((h, w), 255, np.uint8)])
    line = np.array((255, 255, 255) if sum(base) < 380 else (0, 0, 0), np.float32)
    strength = 0.16
    for strip in (out[:2], out[-2:], out[:, :2], out[:, -2:]):
        strip[..., :3] = strip[..., :3] * (1 - strength) + line * strength
    r = round(8 * scale)
    inside, edge = corner(r)
    for flip in ((1, 1), (1, -1), (-1, 1), (-1, -1)):
        part = out[::flip[0], ::flip[1]][:r, :r]
        colour = np.array(part[r - 1, r - 1, :3], np.float32) if part[..., :3].std() < 12 else part[..., :3].astype(np.float32)
        part[..., :3] = (colour * (1 - strength * edge) + line * strength * edge) * inside
        part[..., 3:] = 255 * inside
    return Picture(out)


class Reel:
    """What `AvaCodeStats --tour <folder>` filmed: clips of pictures, and where the controls are in each."""

    def __init__(self, folder):
        self.folder = Path(folder)
        self.manifest = json.loads((self.folder / "tour.json").read_text(encoding="utf-8"))
        self.clips = self.manifest["Clips"]
        self.picture = lru_cache(maxsize=24)(self._picture)

    def count(self, clip):
        return len(self.clips[clip])

    def frame(self, clip, i):
        return self.clips[clip][i]

    def _picture(self, clip, i, bar):
        frame = self.clips[clip][i]
        rgb = cv2.cvtColor(cv2.imread(str(self.folder / frame["File"])), cv2.COLOR_BGR2RGB)
        return as_window(rgb, rgb.shape[1] / frame["Size"][0], bar, frame["Parts"].get("AppIcon"))


class Sheet:
    """A window on the stage: where its top left corner is (or its bottom left one, if it stands on its foot), how large it is
    (pixels per DIP), how solid, and what it shows when."""

    def __init__(self, reel, x, y, k, bar=True, alpha=1.0, foot=False):
        self.reel, self.bar, self.foot = reel, bar, foot
        self.pose = Track(x, y, k, alpha)
        self.cuts = []  # (start, seconds, clip, first, last, curve, fade)
        self.hovers = []  # [start, end, box in DIPs]

    def cut(self, t, clip, first=0, last=None, seconds=0.0, curve=None, fade=0.0):
        self.cuts.append((t, seconds, clip, first, first if last is None else last, curve or (lambda way: way), fade))

    def shown(self, t):
        for start, seconds, clip, first, last, curve, fade in reversed(self.cuts):
            if start <= t:
                way = curve(clamp((t - start) / seconds)) if seconds else 1
                return clip, round(lerp(first, last, way)), start, fade
        return None

    def spot(self, part, t, at=(0.5, 0.5)):
        """Where a point of a control is on the stage."""
        x, y, w, h = self.box(part, t)
        return x + w * at[0], y + h * at[1]

    def box(self, part, t):
        """A control's rectangle on the stage; "window" is all of it."""
        clip, i, *_ = self.shown(t)
        frame = self.reel.frame(clip, i)
        px, py, k, _ = self.pose.at(t)
        top = BAR if self.bar else 0
        height = (frame["Size"][1] + top) * k
        py -= height if self.foot else 0
        if part == "window":
            return px, py, frame["Size"][0] * k, height
        x, y, w, h = part if isinstance(part, (list, tuple)) else frame["Parts"][part]
        return px + x * k, py + (y + top) * k, w * k, h * k

    def draw(self, out, t, eye):
        now = self.shown(t)
        x, y, k, alpha = self.pose.at(t)
        if now is None or alpha <= 0.004:
            return
        clip, i, start, fade = now
        frame = self.reel.frame(clip, i)
        picture = self.reel.picture(clip, i, self.bar)
        x, y, *_ = self.box("window", t)
        ox, oy, zoom = eye
        sx, sy = (x - ox) * zoom + MIDDLE[0], (y - oy) * zoom + MIDDLE[1]
        scale = k * zoom * frame["Size"][0] / picture.w
        cast(out, sx, sy, picture.w * scale / zoom, picture.h * scale / zoom, zoom, alpha)
        if fade and t - start < fade and (before := self.shown(start - 1e-6)) and self.reel.frame(*before[:2])["Size"] == frame["Size"]:
            self.reel.picture(*before[:2], self.bar).draw(out, sx, sy, scale, alpha)
            alpha *= (t - start) / fade
        picture.draw(out, sx, sy, scale, alpha)
        for begin, end, (hx, hy, hw, hh) in self.hovers:
            if begin <= t < end:
                strength = 0.07 * min(1, (t - begin) / 0.08)
                left, top = sx + hx * k * zoom, sy + (hy + (BAR if self.bar else 0)) * k * zoom
                panel(round(hw * 2), round(hh * 2), 10, WHITE).draw(out, left, top, k * zoom / 2, strength)


# ---------- the pointer ----------

@lru_cache(maxsize=1)
def arrow():
    s, size = 8, 2.1
    points = [(1, 1), (1, 17.6), (4.9, 13.9), (7.6, 20.1), (10.3, 18.9), (7.7, 12.9), (13, 12.9)]
    image = Image.new("RGBA", (round(18 * size * s), round(26 * size * s)), (0, 0, 0, 0))
    shape = [((x + 1) * size * s, (y + 1) * size * s) for x, y in points]
    soft = Image.new("L", image.size, 0)
    ImageDraw.Draw(soft).polygon([(x + 5, y + 12) for x, y in shape], fill=150)
    image.putalpha(soft.filter(ImageFilter.GaussianBlur(2.2 * s)))
    d = ImageDraw.Draw(image)
    d.polygon(shape, fill=WHITE)
    d.line([*shape, *shape[:2]], fill=(10, 10, 14), width=round(1.05 * size * s), joint="curve")
    return Picture.of(image.resize((image.width // s, image.height // s), Image.LANCZOS)), 2 * size


@lru_cache(maxsize=1)
def sizer():
    """The pointer on the edge of a window: an arrow to either side."""
    s, size = 8, 2.1
    points = [(1, 5), (5.5, 0.5), (5.5, 3.9), (16.5, 3.9), (16.5, 0.5), (21, 5), (16.5, 9.5), (16.5, 6.1), (5.5, 6.1), (5.5, 9.5)]
    image = Image.new("RGBA", (round(24 * size * s), round(13 * size * s)), (0, 0, 0, 0))
    shape = [((x + 1) * size * s, (y + 1.5) * size * s) for x, y in points]
    d = ImageDraw.Draw(image)
    d.polygon(shape, fill=WHITE)
    d.line([*shape, *shape[:2]], fill=(10, 10, 14), width=round(1.05 * size * s), joint="curve")
    return Picture.of(image.resize((image.width // s, image.height // s), Image.LANCZOS))


def ripple(out, x, y, age):
    """A ring that grows out of a click."""
    if not 0 <= age < 0.5:
        return
    radius, strength = lerp(8, 54, ease_out(age / 0.5)), (1 - age / 0.5) ** 1.5
    x0, y0, x1, y1 = max(0, int(x) - 62), max(0, int(y) - 62), min(W, int(x) + 62), min(H, int(y) + 62)
    if x1 <= x0 or y1 <= y0:
        return
    area = out[y0:y1, x0:x1]
    ring = area.copy()
    at = (round((x - x0) * 16), round((y - y0) * 16))
    cv2.circle(ring, at, round(radius * 16), ORANGE_TEXT, 5, cv2.LINE_AA, 4)
    fill = area.copy()
    cv2.circle(fill, at, round(radius * 16), ORANGE_TEXT, -1, cv2.LINE_AA, 4)
    area[:] = cv2.addWeighted(cv2.addWeighted(area, 1 - 0.28 * strength, fill, 0.28 * strength, 0), 1 - strength, ring, strength, 0)


# ---------- the film ----------

class Film:
    def __init__(self):
        self.t = 0.0
        self.sheets = []
        self.sheet = None  # the window that point, show and look mean
        self.eye = Eye(*MIDDLE, 1.0)
        self.pointer = Track(W * 0.62, H * 0.72)
        self.arcs = []  # (start, seconds, sideways) for a slightly bent way
        self.visible = Track(0.0)
        self.clicks = []
        self.sizing = []  # (start, end) while the pointer drags the edge of a window
        self.captions = []  # [start, end, kicker, headline, sub, aside]
        self.chords = []  # [start, end, keys, what they do, when they are pressed]
        self.layers = {"under": [], "over": []}  # (start, end, draw(out, seconds since start, seconds until end))

    # --- directing: what happens next ---

    def wait(self, seconds):
        self.t += seconds

    def add(self, sheet):
        self.sheets.append(sheet)
        self.sheet = sheet
        return sheet

    def layer(self, draw, seconds, where="under", start=None):
        start = self.t if start is None else start
        self.layers[where].append((start, start + seconds, draw))

    def say(self, kicker, headline, sub="", aside=False, delay=0.0):
        """Puts up a caption, which stays until the next one or hush(): along the foot, or aside in a column on the left."""
        self.hush(self.t + delay)
        self.captions.append([self.t + delay + 0.12, math.inf, kicker, headline, sub, aside])

    def hush(self, at=None):
        if self.captions and self.captions[-1][1] == math.inf:
            self.captions[-1][1] = self.t if at is None else at

    def show(self, clip, i=0, fade=0.05):
        self._leave()
        self.sheet.cut(self.t, clip, i, fade=fade)

    def play(self, clip, seconds, first=0, last=None, curve=None, wait=True):
        """Plays a clip. When it was filmed with the pointer over a chart, the pointer goes along."""
        self._leave()
        reel = self.sheet.reel
        last = reel.count(clip) - 1 if last is None else last
        curve = curve or (lambda way: way)
        self.sheet.cut(self.t, clip, first, last, seconds, curve)
        if reel.frame(clip, first)["Pointer"]:
            steps = max(2, round(seconds * FPS))
            for n in range(1, steps + 1):
                way = lerp(first, last, curve(n / steps))
                a, b = reel.frame(clip, math.floor(way))["Pointer"], reel.frame(clip, math.ceil(way))["Pointer"]
                here = [lerp(p, q, way % 1) for p, q in zip(a, b)]
                self.pointer.to(self.sheet.spot((*here, 0, 0), self.t), self.t + n * seconds / steps)
        if wait:
            self.t += seconds

    def point(self, part, at=(0.5, 0.5), seconds=None, hover=True, wait=True):
        """The pointer goes to a control, or to the start of a clip that was filmed with it. On its way out of a chart, the box
        with the values goes away."""
        self._leave()
        left = f"{self.sheet.shown(self.t)[0]}-left"
        if part in self.sheet.reel.clips:
            goal = self.sheet.spot((*self.sheet.reel.frame(part, 0)["Pointer"], 0, 0), self.t)
        else:
            goal = self.sheet.spot(part, self.t, at)
        seconds = self.move(goal, seconds, wait)
        if left in self.sheet.reel.clips:
            self.sheet.cut(self.t - seconds / 2 if wait else self.t + seconds / 2, left, fade=0.1)
        if hover and isinstance(part, str) and ":" in part:  # rows light up under the pointer, as they do in the app
            clip, i, *_ = self.sheet.shown(self.t)
            self.sheet.hovers.append([self.t - 0.08, math.inf, self.sheet.reel.frame(clip, i)["Parts"][part]])

    def move(self, goal, seconds=None, wait=True):
        here = self.pointer.at(self.t)
        distance = math.dist(here, goal)
        seconds = seconds or clamp(0.3 + distance * 0.00042, 0.3, 0.85)
        self.pointer.to(goal, self.t, seconds)
        self.arcs.append((self.t, seconds, np.array([goal[1] - here[1], here[0] - goal[0]]) * 0.05))
        if wait:
            self.t += seconds
        return seconds

    def _leave(self):
        for hover in self.sheet.hovers if self.sheet else []:
            hover[1] = min(hover[1], self.t)

    def click(self, settle=0.1):
        self.clicks.append(self.t + 0.05)
        self.t += settle

    def press(self, *keys, does="", settle=0.12):
        """Presses keys together. Their caps stay until others are pressed or release()."""
        if not self.chords or self.chords[-1][1] < math.inf or self.chords[-1][2] != keys:
            self.release()
            self.chords.append([self.t, math.inf, keys, does, []])
            self.t += 0.3
        self.chords[-1][4].append(self.t)
        self.t += settle

    def release(self):
        if self.chords and self.chords[-1][1] == math.inf:
            self.chords[-1][1] = self.t

    def pointer_on(self, on=True, seconds=0.2):
        self.visible.to((1.0 if on else 0.0,), self.t, seconds)

    def look(self, *parts, seconds=0.9, most=1.8, page="Host", ahead=0.0):
        """The camera moves to where these controls fill the room above the captions; without any, back to the whole window.
        Its left and upper edge don't cut through what is beside the page or above it. ahead: to where they will be by then."""
        if not parts:
            self.eye.to((*MIDDLE, 1.0), self.t, seconds)
            return
        boxes = [self.sheet.box(p, self.t + ahead) for p in parts]
        x0, y0 = min(b[0] for b in boxes), min(b[1] for b in boxes)
        x1, y1 = max(b[0] + b[2] for b in boxes), max(b[1] + b[3] for b in boxes)
        zoom = min(most, 1736 / (x1 - x0), 798 / (y1 - y0))
        x, y = (x0 + x1) / 2, (y0 + y1) / 2 + (MIDDLE[1] - 427) / zoom  # from 28 to 826, where the captions' band begins
        left, top, *_ = self.sheet.box(page, self.t + ahead)
        x = max(x, left + MIDDLE[0] / zoom) if x0 >= left else x
        y = max(y, top + (MIDDLE[1] - 28) / zoom) if y0 >= top else y
        self.eye.to((x, y, zoom), self.t, seconds)

    # --- drawing ---

    def picture(self, t):
        out = backdrop().copy()
        eye = self.eye.at(t)
        for sheet in self.sheets:
            sheet.draw(out, t, eye)
        self._layers(out, t, "under")
        self._band(out, t, eye)
        self._captions(out, t)
        self._keys(out, t)
        self._pointer(out, t, eye)
        self._layers(out, t, "over")
        return out

    def _layers(self, out, t, where):
        for start, end, draw in self.layers[where]:
            if start <= t < end:
                draw(out, t - start, end - t)

    def _band(self, out, t, eye):
        """Fades the foot of a window that the camera is close to, so that captions stand on something calm."""
        reach = 0.0
        for sheet in self.sheets:
            alpha = sheet.pose.at(t)[3]
            if sheet.shown(t) and alpha > 0.01 and not sheet.foot:
                _, y, _, h = sheet.box("window", t)
                reach = max(reach, alpha * span((y + h - eye[1]) * eye[2] + MIDDLE[1], 900, 960))
        if reach > 0.004:
            fade = band_ramp(812, 900) * reach
            area = out[812:]
            area[:] = (area * (1 - fade) + np.array(INK, np.float32) * fade).astype(np.uint8)

    def _captions(self, out, t):
        for start, end, kicker, headline, sub, aside in self.captions:
            if not start <= t < end + 0.16:
                continue
            if aside:
                x, lines, y = ASIDE_X, [], 0
                for words, face, size, fill, tracking, step in (
                        (kicker, BLACK, 28, "gradient", 5, 78), (headline, BLACK, 78, WHITE, 0, 90), (sub, REG, 32, SOFT, 0, 44)):
                    for line in words.split("\n") if words else []:
                        lines.append((line, face, size, y, fill, tracking))
                        y += step
                    y += 6 if words == headline else 0
                lines = [(words, face, size, H / 2 - y / 2 + at + 30, fill, tracking) for words, face, size, at, fill, tracking in lines]
            else:
                x, lines = CAPTION_X, [(kicker, BLACK, 26, 934, "gradient", 5), (headline, BLACK, 54, 985, WHITE, 0), (sub, REG, 27, 1036, SOFT, 0)]
            gone = span(t, end, end + 0.16)
            for n, (words, face, size, y, fill, tracking) in enumerate(lines):
                a = ease_out(span(t, start + 0.05 * n, start + 0.05 * n + 0.4))
                write(out, words, face, size, x, y + 26 * (1 - a) - 10 * gone, fill, a * (1 - gone), tracking=tracking, shadow=False)

    def _keys(self, out, t):
        """Key caps at the right of the captions; they go down when they are pressed."""
        for start, end, keys, note, presses in self.chords:
            if not start <= t < end:
                continue
            alpha = ease_out(span(t, start, start + 0.15)) * span(end - t, 0, 0.08)
            down = max([0.0, *(1 - abs(span(t, at - 0.06, at + 0.16) * 2 - 1) for at in presses)])
            widths = [max(84, round(length(key, SEMI, 32)) + 48) for key in keys]
            x = W - CAPTION_X - sum(widths) - 14 * (len(keys) - 1)
            write(out, note, REG, 27, x - 28, 978, SOFT, alpha, anchor="right", shadow=False)
            for key, width in zip(keys, widths):
                panel(width, 84, 14, (24, 24, 32, 255), (255, 255, 255, 60)).draw(out, x, 940, 1, alpha)
                panel(width, 76, 14, (58, 58, 70, 255), (255, 255, 255, 90)).draw(out, x, 936 + 6 * down, 1, alpha)
                if down > 0.02:
                    panel(width, 76, 14, (*ORANGE_TEXT, 60), (*ORANGE_TEXT, 255), 3).draw(out, x, 936 + 6 * down, 1, alpha * down)
                write(out, key, SEMI, 32, x + width / 2, 973 + 6 * down, WHITE, alpha, anchor="middle", shadow=False)
                x += width + 14

    def _pointer(self, out, t, eye):
        alpha = self.visible.at(t)[0]

        def seen(x, y):
            return (x - eye[0]) * eye[2] + MIDDLE[0], (y - eye[1]) * eye[2] + MIDDLE[1]

        pressed = 0.0
        for at in self.clicks:
            ripple(out, *seen(*self.pointer.at(at)), t - at)
            pressed = max(pressed, 1 - abs(span(t, at - 0.07, at + 0.13) * 2 - 1))
        if alpha > 0.01:
            x, y = self.pointer.at(t)
            for start, seconds, sideways in self.arcs:
                if start < t < start + seconds:
                    x, y = np.array((x, y)) + sideways * math.sin(math.pi * ease((t - start) / seconds))
            x, y = seen(x, y)
            if any(start <= t < end for start, end in self.sizing):
                sizer().draw(out, x - sizer().w / 2, y - sizer().h / 2, 1, alpha)
            else:
                picture, tip = arrow()
                size = 1 - 0.14 * pressed
                picture.draw(out, x - tip * size, y - tip * size, size, alpha)


@lru_cache(maxsize=4)
def band_ramp(top, solid):
    way = np.clip((np.arange(top, H, dtype=np.float32) - top) / (solid - top), 0, 1)
    return (way * way * (3 - 2 * way))[:, None, None]


# ---------- encoding ----------

FFMPEG = imageio_ffmpeg.get_ffmpeg_exe()


MP4 = ["-vf", "scale=out_color_matrix=bt709:out_range=tv", "-c:v", "libx264", "-preset", "slow", "-aq-mode", "3", "-pix_fmt", "yuv420p",
       "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv", "-crf"]


def _begin(make):
    """Every process directs the film for itself: scenes are functions, which can't be handed over."""
    global film
    cv2.setNumThreads(2)
    film = make()


def _part(job):
    first, last, path, width, fps, codec = job
    height = width * H // W
    encoder = subprocess.Popen(
        [FFMPEG, "-y", "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{width}x{height}", "-r", str(fps), "-i", "-",
         *codec, "-threads", "2", str(path)], stdin=subprocess.PIPE)
    for n in range(first, last):
        picture = film.picture(n / fps)
        encoder.stdin.write((picture if width == W else cv2.resize(picture, (width, height), interpolation=cv2.INTER_AREA)).tobytes())
    encoder.stdin.close()
    if encoder.wait() != 0:
        raise RuntimeError(f"ffmpeg failed on {path}")
    return last - first


def _render(make, path, width, fps, codec, finish):
    """Draws the film that make() directs in parts of about four seconds, as many at a time as half the processors, and has ffmpeg join them."""
    total, size = round(make().t * fps), round(4 * fps)
    with tempfile.TemporaryDirectory() as folder:
        parts = [(a, min(total, a + size), Path(folder) / f"{a:06}.mkv", width, fps, codec) for a in range(0, total, size)]
        done = 0
        with multiprocessing.Pool(max(1, (os.cpu_count() or 4) // 2), _begin, [make]) as pool:
            for frames in pool.imap_unordered(_part, parts):
                done += frames
                print(f"\r{path.name}: {done / total:4.0%}", end="", flush=True)
        listing = Path(folder) / "parts.txt"
        listing.write_text("".join(f"file '{p[2].as_posix()}'\n" for p in parts))
        subprocess.run([FFMPEG, "-y", "-loglevel", "error", "-f", "concat", "-safe", "0", "-i", str(listing), *finish, str(path)], check=True)
    print(f"\r{path.name}: {total / fps:.1f} s, {path.stat().st_size / 1e6:.1f} MB")


def encode(make, path, quality=24):
    _render(make, path, W, FPS, [*MP4, str(quality)], ["-c", "copy", "-movflags", "+faststart"])


def encode_gif(make, path, width, fps, colours=192):
    """One palette for all of it, and only what changes in a frame is stored."""
    _render(make, path, width, fps, ["-c:v", "libx264rgb", "-qp", "0", "-preset", "ultrafast"], [
        "-filter_complex", f"split[a][b];[a]palettegen=max_colors={colours}:stats_mode=diff[p];"
        "[b][p]paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle"])


def contact_sheet(film, path, times, columns=4, width=640):
    """Several moments on one picture, to check the film without encoding it."""
    height = width * H // W
    sheet = np.zeros((height * math.ceil(len(times) / columns), width * columns, 3), np.uint8)
    for n, t in enumerate(times):
        cell = cv2.resize(film.picture(t), (width, height), interpolation=cv2.INTER_AREA)
        cv2.putText(cell, f"{t:.1f}", (8, 22), cv2.FONT_HERSHEY_SIMPLEX, 0.6, (255, 230, 0), 1, cv2.LINE_AA)
        y, x = n // columns * height, n % columns * width
        sheet[y:y + height, x:x + width] = cell
    cv2.imwrite(str(path), cv2.cvtColor(sheet, cv2.COLOR_RGB2BGR))
