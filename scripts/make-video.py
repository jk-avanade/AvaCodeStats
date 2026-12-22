# /// script
# requires-python = ">=3.11"
# dependencies = ["pillow>=10", "numpy>=2", "opencv-python-headless>=4.9", "imageio-ffmpeg>=0.5"]
# ///
"""Cuts what `AvaCodeStats --tour <folder>` filmed into the showcase video: docs/tour.mp4 and docs/tour.gif.

    uv run scripts/make-video.py artifacts/tour                          # both files; takes about ten minutes
    uv run scripts/make-video.py artifacts/tour --still 12.5 still.png   # one moment, full size
    uv run scripts/make-video.py artifacts/tour --sheet sheet.png burn   # a scene (or all of them) on one picture

The scenes below read like a script; stage.py has the windows, the camera, the pointer and the captions.
showcase.ps1 does all of it, from made-up usage to both files.
"""
import math
import sys
from functools import lru_cache, partial
from pathlib import Path

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont

from stage import (BLACK, FONTS, H, ICONS, REG, SEMI, SOFT, W, WHITE, Film, Picture, Reel, Sheet, back, cast, contact_sheet, ease, ease_out,
                   encode, encode_gif, font, lerp, panel, span, write)

GIF_WIDTH, GIF_FPS = 880, 12.5
GOOD, WARN, BAD = (76, 199, 119), (224, 165, 38), (255, 153, 164)  # the app's status colours, dark Avanade look
LEFT, TOP, K = 264, 20, 1.1  # where the dashboard stands, and its pixels per DIP


# ---------- the ring, as the app draws it ----------

@lru_cache(maxsize=128)
def ring_picture(i):
    return Picture.of(Image.open(reel.folder / reel.manifest["Ring"][i]["File"]))


def draw_ring(out, used, x, y, size, alpha=1.0):
    """The ring with this much of the quota used, its centre at (x, y)."""
    frames = reel.manifest["Ring"]
    i = min(range(len(frames)), key=lambda n: abs(frames[n]["Used"] - used))
    ring_picture(i).draw(out, x - size / 2, y - size / 2, size / 600, alpha)


def name(out, t, left, x, y, line, size=124):
    """The ring, which sweeps like a gauge when it is switched on, the name, and a line below."""
    used = reel.manifest["Ring"][-1]["Used"]
    gone = 1 - ease_out(left / 0.3)
    draw_ring(out, used * (1 - ease(span(t, 0.2, 0.6)) + ease(span(t, 0.6, 1.8))), x, y, 280, 1 - gone)
    write(out, "AvaCodeStats", BLACK, size, x + 178, y - 40 - 12 * gone, alpha=1 - gone)
    come = ease_out(span(t, 0.25, 0.75))
    write(out, line, SEMI, 39, x + 184, y + 62 + 18 * (1 - come) - 12 * gone, SOFT, come * (1 - gone))


# ---------- the corner of the screen ----------

BAR = 1.7  # pixels per DIP
TRAY = (W - 222 * BAR, H - 24 * BAR)  # the middle of the ring
FLYOUT = H - 48 * BAR - 20  # where a popup or a notification ends


@lru_cache(maxsize=1)
def taskbar():
    width, height = 1240, round(48 * BAR)
    image = Image.new("RGBA", (width, height), (28, 28, 32, 240))
    d = ImageDraw.Draw(image)
    d.line((0, 0, width, 0), fill=(255, 255, 255, 40), width=2)
    clock, date = reel.manifest["Clock"].split("\n")
    small, icons = font(REG, round(12 * BAR)), ImageFont.truetype(FONTS + ICONS, round(16 * BAR))
    for line, y in ((clock, 16), (date, 32)):
        d.text((width - 44 * BAR, y * BAR), line, font=small, fill=WHITE, anchor="rm")
    for glyph, x in (("\uea8f", 22), ("\ue83f", 138), ("\ue767", 164), ("\ue701", 190), ("\ue70e", 256)):  # bell, battery, volume, Wi-Fi, more
        d.text((width - x * BAR, 24 * BAR), glyph, font=icons, fill=WHITE, anchor="mm")
    fade = Image.linear_gradient("L").rotate(90, expand=True).resize((420, height))
    mask = Image.new("L", image.size, 255)
    mask.paste(fade, (0, 0))
    image.putalpha(Image.fromarray((np.asarray(image.getchannel("A"), np.uint16) * np.asarray(mask) // 255).astype(np.uint8)))
    return Picture.of(image)


def corner(used=lambda t: 1):
    """The taskbar with the ring in its tray, which shows this much used."""
    def draw(out, t, left):
        y = 90 * (1 - ease_out(t / 0.45)) + 90 * ease(1 - left / 0.3)
        taskbar().draw(out, W - 1240, H - 48 * BAR + y)
        draw_ring(out, used(t), TRAY[0], TRAY[1] + y, 17 * BAR)
    return draw


# ---------- scenes ----------

def opening(film):
    film.layer(lambda out, t, left: name(out, t, left, 508, H / 2, "Stay on pace with every AI coding subscription"), 2.9)
    film.wait(2.9)


# Used and an even pace, as in demo-data.py.
SUBSCRIPTIONS = [("GitHub Copilot", 0.75, 0.70), ("Claude", 0.67, 0.65), ("Codex", 0.93, 0.62), ("Antigravity", 0.49, 0.36), ("Grok Bot", 0.11, 0.20)]


def question(film):
    """Five subscriptions fill up. Which of them are too fast?"""
    def draw(out, t, left):
        gone = 1 - ease_out(left / 0.25)
        for i, (words, used, pace) in enumerate(SUBSCRIPTIONS):
            start = 0.16 * i
            come, y = ease_out(span(t, start, start + 0.4)) * (1 - gone), 176 + 112 * i
            write(out, words, BLACK, 50, LEFT - 40 * (1 - ease_out(span(t, start, start + 0.4))), y - 4, alpha=come)
            x, width, tall = 760, 896, 44
            panel(width, tall, 12, (255, 255, 255, 30)).draw(out, x, y - tall / 2, 1, come)
            judged = ease(span(t, 1.55 + 0.07 * i, 1.85 + 0.07 * i))
            full = used * ease(span(t, start + 0.1, start + 1.2))
            colour = GOOD if used <= pace + 0.03 else BAD if used > pace + 0.2 else WARN
            bar(out, x, y, width, tall, full, min(full, pace) if used > pace + 0.03 else 0, colour, judged, come)
            drop = back(span(t, 1.45 + 0.07 * i, 1.75 + 0.07 * i))
            panel(8, 72, 3, (255, 255, 255, 255)).draw(out, x + width * pace - 4, y - 36 - 26 * (1 - drop), 1, judged * (1 - gone))
        come = ease_out(span(t, 1.75, 2.15))
        write(out, "Are you on pace?", BLACK, 128, LEFT, 860 + 40 * (1 - come), "gradient", come * (1 - gone))
    film.layer(draw, 3.7)
    film.wait(3.7)


def bar(out, x, y, width, tall, full, split, colour, judged, alpha):
    """A bar filled to a share. Once judged, it shows its colour: all of it, or what is past the split."""
    end = max(tall, round(width * full))
    shape = panel(end, tall, 12, WHITE)
    strip = shape.sizes[0].astype(np.float32)
    past = np.arange(end)[None, :, None] >= width * split
    tone = np.where(past, 1, 0) * judged
    colours = np.array((236, 236, 242)) * (1 - tone) + np.array(colour) * tone
    strip[..., :3] = colours * strip[..., 3:] / 255
    Picture(strip.astype(np.uint8)).draw(out, x, round(y - tall / 2), 1, alpha)


def ring(film):
    """The ring grows out of the tray and explains itself."""
    film.wait(0.1)
    film.say("IN THE TRAY", "One ring says\nif you’re on pace", "It follows the quota that is\nfurthest over pace.", aside=True)
    centre, size, pace, used = (1420, 440), 580, reel.manifest["Ring"][0]["Pace"], reel.manifest["Ring"][-1]["Used"]
    in_hand, over = (1.5, 3.05), 3.75

    def at(share, reach):
        angle = math.radians(share * 360 - 90)
        return centre[0] + math.cos(angle) * reach, centre[1] + math.sin(angle) * reach

    def label(out, words, share, end, anchor, alpha):
        """A line from the ring to its name."""
        a, b = at(share, size * (0.54 if share == pace else 0.475)), end
        if alpha <= 0.01:
            return
        ink = out.copy()
        cv2.line(ink, [round(v * 16) for v in a], [round(v * 16) for v in b], WHITE, 3, cv2.LINE_AA, 4)
        out[:] = cv2.addWeighted(out, 1 - alpha, ink, alpha, 0) if alpha < 1 else ink
        write(out, words, SEMI, 32, b[0] + (14 if anchor == "left" else -14 if anchor == "right" else 0), b[1] + (26 if anchor == "middle" else 0), alpha=alpha, anchor=anchor)

    def now(t):
        """What it shows: down to nothing, then under pace, then over."""
        share = lerp(used, 0, ease(span(t, 0, 0.5)))
        share = lerp(share, 0.4, ease(span(t, 0.7, 1.4)))
        return lerp(share, used, ease(span(t, in_hand[1], over)))

    def draw(out, t, left):
        grown = ease(span(t, 0, 0.6)) * ease(left / 0.45)
        x, y = lerp(TRAY[0], centre[0], grown), lerp(TRAY[1], centre[1], grown)
        draw_ring(out, now(t), x, y, lerp(17 * BAR, size, grown), span(grown, 0, 0.1))
        off = span(left, 0.4, 0.6)
        label(out, "Used so far", 0.18, (centre[0] + 292, centre[1] - 146), "left", ease_out(span(t, 1.2, 1.5)) * off)
        label(out, "Even pace today", pace, (centre[0] - 262, centre[1] + 262), "right", ease_out(span(t, 1.6, 1.9)) * off)
        label(out, "Budget in hand", 0.5, (centre[0] + 26, centre[1] + 326), "left", ease_out(span(t, 2.0, 2.3)) * (1 - span(t, in_hand[1], in_hand[1] + 0.2)))
        label(out, "Over pace", 0.79, (centre[0] - 316, centre[1] - 84), "right", ease_out(span(t, over, over + 0.3)) * off)
    film.ring = film.t, now
    film.layer(draw, 5.4)
    film.wait(5.4)


@lru_cache(maxsize=4)
def toast(title, message):
    """A notification, as Windows shows it."""
    k, w = 1.86, 364
    inner = (w - 32) * k
    bold, plain = font(SEMI, round(14 * k)), font(REG, round(14 * k))

    def wrap(words, face):
        lines = [""]
        for word in words.split():
            longer = f"{lines[-1]} {word}".strip()
            lines[-1:] = [longer] if face.getlength(longer) <= inner else [lines[-1], word]
        return lines
    rows = [(line, bold, WHITE) for line in wrap(title, bold)] + [(line, plain, (200, 200, 206)) for line in wrap(message, plain)]
    tall = round((44 + 20 * len(rows) + 14) * k)
    image = Image.new("RGBA", (round(w * k), tall), (0, 0, 0, 0))
    ImageDraw.Draw(image).rounded_rectangle((0, 0, image.width - 1, tall - 1), 8 * k, fill=(44, 44, 48, 255), outline=(92, 92, 98, 255), width=2)
    d = ImageDraw.Draw(image)
    icon = Image.open(reel.folder / reel.manifest["Ring"][-1]["File"]).resize((round(18 * k),) * 2, Image.LANCZOS)
    image.alpha_composite(icon, (round(15 * k), round(11 * k)))
    d.text((40 * k, 20 * k), "AvaCodeStats", font=font(REG, round(12 * k)), fill=(214, 214, 220), anchor="lm")
    d.text((image.width - 18 * k, 20 * k), "\ue8bb", font=font(ICONS, round(9 * k)), fill=(190, 190, 196), anchor="mm")
    for i, (line, face, colour) in enumerate(rows):
        d.text((16 * k, (50 + 20 * i) * k), line, font=face, fill=colour, anchor="lm")
    return Picture.of(image)


def alerts(film):
    """The notifications for the usage in the film, in the app's own words."""
    film.say("ALERTS", "A warning\nbefore it’s gone", "At 75% and 90% used, and when a\nquota is far over pace. You set the levels.", aside=True)
    cards = [toast(a["Title"], a["Message"]) for a in reel.manifest["Alerts"]]
    beat = 0.62

    def draw(out, t, left):
        gone, foot, places = ease(1 - left / 0.3), FLYOUT, []
        for i in reversed(range(len(cards))):
            card, come = cards[i], ease_out(span(t, 0.15 + beat * i, 0.6 + beat * i))
            places.append((card, W - 20 - card.w + (card.w + 90) * (1 - come + gone), foot - card.h))
            foot -= (card.h + 16) * ease(span(t, 0.05 + beat * i, 0.45 + beat * i))
        for card, x, y in places:
            cast(out, x, y, card.w, card.h)
        for card, x, y in places:
            card.draw(out, x, y)
    film.layer(draw, 4.1)
    film.wait(4.1)


def popup(film):
    """A click on the ring opens the popup: each profile, and on to the dashboard."""
    k = 1.6
    film.pointer.to((1330, 820), film.t)
    film.pointer_on()
    film.say("ONE CLICK", "Every quota\nat a glance", "What’s left, how that compares with an\neven pace, and when it resets.", aside=True)
    film.move(TRAY, 0.55)
    film.click(0.15)
    sheet = film.add(Sheet(reel, W - 20 - 380 * k, FLYOUT + 70, k, bar=False, alpha=0, foot=True))
    sheet.cut(film.t, "popup")
    sheet.pose.to((W - 20 - 380 * k, FLYOUT, k, 1), film.t, 0.28, ease_out)
    film.wait(1.25)
    for profile, i in (("Personal", 2), ("Work", 1)):  # Work is last: it has one quota, so the popup gets short
        film.point(profile)
        film.click()
        film.show("popup", i)
        film.wait(0.6)
    film.point("Open dashboard")
    film.click(0.15)
    sheet.pose.to((W - 20 - 380 * k, FLYOUT + 40, k, 0), film.t, 0.22)
    start, (begun, now) = film.scenes["ring"][0] - 0.3, film.ring
    film.layer(corner(lambda t: now(t + start - begun)), film.t + 0.25 - start, start=start)


def dashboard(film):
    """The window opens, and stays for the rest of the film."""
    grow = 0.05
    film.hush()
    film.wait(0.1)
    sheet = film.add(Sheet(reel, LEFT + 696 * grow, TOP + 437 * grow, K * (1 - grow), alpha=0))
    sheet.cut(film.t, "limits")
    sheet.pose.to((LEFT, TOP, K, 1), film.t, 0.35, ease_out)
    film.wait(0.2)


def limits(film):
    film.say("LIMITS", "What’s left, by subscription", "The tick is where an even pace would be")
    film.move(film.sheet.spot("antigravity:default:gemini-5h", film.t, (0.62, 0.6)), 0.7, wait=False)
    film.wait(0.75)
    film.look("group:antigravity:default", "claude-code:default:weekly_all")
    film.wait(1.0)
    fold(film)
    film.wait(0.9)


def fold(film):
    """Folds the subscription with the most quotas to its most pressing one."""
    film.point("group:antigravity:default", (0.06, 0.5))
    film.wait(0.15)
    film.click()
    film.show("limits", 1, fade=0.14)


def starred(film):
    """A star for three quotas; two more have one already. Then just those five, in the window and in the popup."""
    film.say("STARRED", "Follow just the ones that matter", "A star for each, from any subscription")
    if film.sheet.shown(film.t)[1] == 0:
        fold(film)
        film.wait(0.15)
    film.look("group:antigravity:default", "codex:default:primary_10080", seconds=0.8)
    for i, quota in enumerate(("antigravity:default:gemini-weekly", "claude-code:default:weekly_all", "codex:default:primary_10080")):
        film.point(f"star:{quota}", seconds=0.6 if i == 0 else 0.35)
        film.click()
        film.show("starred", i)
        film.wait(0.12)
    film.wait(0.2)
    film.look(seconds=0.75)
    film.point("ProfileStarred", seconds=0.75)
    film.click()
    film.show("starred", 3)
    film.wait(0.8)

    window, k = film.sheet, 1.55
    x = W - 20 - 380 * k
    film.layer(corner(), 3.0)
    film.move(TRAY, 0.7)
    film.click()
    tray = film.add(Sheet(reel, x, FLYOUT + 40, k, bar=False, alpha=0, foot=True))
    tray.cut(film.t, "popup", 3)
    tray.pose.to((x, FLYOUT, k, 1), film.t, 0.28, ease_out)
    film.wait(1.6)
    film.click()  # the ring closes it too
    tray.pose.to((x, FLYOUT + 40, k, 0), film.t, 0.2)
    film.sheet = window
    film.point("ProfileUnified", seconds=0.65)
    film.click()
    film.show("starred", 4)
    film.wait(0.2)


def burn(film):
    film.look(seconds=0.8)
    film.point("NavBurn", (0.5, 0.5), seconds=0.75)
    film.click()
    film.show("burn")
    film.say("BURN", "Every quota on one chart", "24 hours to 90 days, with or without the 5-hour windows")
    film.wait(0.45)
    film.look("OvHero", "OvGroups", "OvChart", "RangeHost")
    film.point("burn-hover", seconds=0.85)
    film.play("burn-hover", 2.1, curve=ease)
    for choice, i in (("7 days", 1), ("WindowAll", 2), ("WindowWeekly", 1)):
        film.point(choice)
        film.click()
        film.show("burn", i)
        film.wait(0.55 if i == 1 else 0.75)
    film.look(seconds=0.8)
    film.point("OvKpis", (0.32, 0.4), seconds=0.6, wait=False)
    film.play("burn-scroll", 0.9)
    film.wait(0.1)


def quota(film):
    film.look("OvRows", seconds=0.7)
    film.point("codex:default:primary_10080", (0.3, 0.45), seconds=0.6)
    film.wait(0.2)
    film.click()
    film.show("quota", 0)
    film.say("DRILL IN", "See when it runs out", "Budget per day, a projection, and earlier periods")
    film.look("Ring", "Kpis", seconds=0.8)
    film.wait(1.7)
    film.look(seconds=0.8)
    film.play("quota-scroll", 0.7)
    film.look("TabPeriod", "Chart", seconds=0.8)
    film.point("quota-hover", seconds=0.6)
    film.play("quota-hover", 1.7, curve=ease)
    for i, tab in enumerate(("TabDaily", "TabHistory"), 1):
        film.point(tab)
        film.click()
        film.show("quota", i)
        film.wait(0.85)


def pace(film):
    film.look(seconds=0.75)
    film.point("NavPace", seconds=0.7)
    film.click()
    film.show("pace")
    film.say("PACE", "Over or under, over time", "Above the line you’re too fast, below it you have budget in hand")
    film.wait(0.35)
    film.look("OvHero", "OvGroups", "OvChart", "RangeHost")
    film.point("pace-hover", seconds=0.85)
    film.play("pace-hover", 2.3, curve=ease)


def profiles(film):
    film.say("PROFILES", "Work. Personal. All.", "Apart or together, one click")
    film.look("PageTitle", "ProfileSwitch", "OvGroups", "OvChart", seconds=0.7)
    for i, profile in enumerate(("ProfileWork", "ProfilePersonal", "ProfileUnified"), 1):
        film.point(profile, seconds=0.5 if i == 1 else 0.3)
        film.click()
        film.show("pace", i)
        film.wait(0.75 if i < 3 else 0.3)


def cost(film):
    film.look(seconds=0.75)
    film.point("NavCost", seconds=0.7)
    film.click()
    film.show("cost")
    film.say("COST", "What it would cost at API prices", "Read from the tools’ own logs on this PC")
    film.wait(0.3)
    film.look("Total", "Providers", "Chart", "Range30")
    film.point("cost-hover", seconds=0.8)
    film.play("cost-hover", 1.6, curve=ease)
    film.look(seconds=0.8)
    film.play("cost-scroll", 0.9)
    film.point("ByDay", seconds=0.4)
    film.click()
    film.show("cost", 1)
    film.wait(0.6)


def tokens(film):
    film.point("NavTokens", seconds=0.6)
    film.click()
    film.show("tokens")
    film.say("TOKENS", "By tool, model and day", "Cached or not, in and out")
    film.look("Total", "Providers", "Chart", "Totals")
    film.wait(2.4)


def keyboard(film):
    film.pointer_on(False)
    film.look(seconds=0.6)
    film.say("KEYBOARD", "No mouse needed")
    film.wait(0.5)
    film.press("Ctrl", "1", does="any page")
    film.show("keyboard")
    film.wait(0.45)
    film.look("group:antigravity:default", "codex:default:primary_10080", seconds=0.8)
    film.wait(0.6)
    for i in (1, 2, 3):
        film.press("Tab", does="next quota")
        film.show("keyboard", i, fade=0.06)
        film.wait(0.22)
    film.press("Enter", does="open it")
    film.show("keyboard", 4)
    film.look(seconds=0.7)
    film.wait(0.75)
    film.press("Alt", "\u2190", does="back to the same place")
    film.show("keyboard", 5)
    film.wait(0.8)
    film.release()


def size(film):
    """The pointer drags the right edge of the window."""
    film.show("narrow")
    film.say("ANY SIZE", "It fits the room you give it")
    film.pointer_on()
    edge = film.sheet.spot("window", film.t, (1, 0.55))
    film.move(edge, 0.5)
    count, seconds = reel.count("narrow"), 1.5
    film.sizing.append((film.t - 0.06, film.t + 2 * seconds + 0.5))
    for first, last in ((0, count - 1), (count - 1, 0)):
        start = film.t
        film.play("narrow", seconds, first, last, ease, wait=False)
        for n in range(1, round(seconds * 60) + 1):
            now = start + n / 60
            film.pointer.to(film.sheet.spot("window", now, (1, 0.55)), now)
        film.wait(seconds + (0.25 if first == 0 else 0))


def open_settings(film):
    film.point("NavSettings", seconds=0.55)
    film.click()
    film.show("settings")


def settings(film):
    open_settings(film)
    film.say("SETTINGS", "Your levels, your profiles", "When to warn you, and which profile each subscription belongs to")
    film.wait(0.6)
    film.play("settings-scroll", 0.9, wait=False)
    film.look("WarnSlider", "Subscriptions", seconds=1.0, ahead=1.0)
    film.move(film.sheet.spot("Subscriptions", film.t + 1, (0.78, 0.1)), 1.1, wait=False)  # to the profile of the first one
    film.wait(2.6)
    film.play("settings-scroll", 0.7, reel.count("settings-scroll") - 1, 0, wait=False)


def looks(film):
    """Settings changes the look; then all four at once."""
    if not film.sheet.shown(film.t)[0].startswith("settings"):
        open_settings(film)
    film.say("YOUR LOOK", "Light or dark, Default or Avanade")
    film.look("ThemeSystem", "BrandAvanade", "StartWithWindows", "TrayQuota", seconds=0.8, ahead=0.8)
    film.wait(0.7)  # until the page has scrolled back
    for i, choice in enumerate(("ThemeLight", "BrandDefault", "ThemeDark", "BrandAvanade"), 1):
        film.point(choice, seconds=0.55 if i == 1 else 0.3)
        film.click()
        film.show("settings", i, fade=0.16)
        film.wait(0.35)
    film.show("looks", 0, fade=0.2)
    film.pointer_on(False)
    window, gap = film.sheet, 56
    _, _, w, h = window.box("window", film.t)
    for i in (1, 2, 3):
        other = Sheet(reel, LEFT + (w + gap) * (i % 2), TOP + (h + gap) * (i // 2), K)
        other.cut(film.t - 1, "looks", i)
        other.pose.to((*other.pose.at(0)[:3], 0), 0)
        other.pose.to((*other.pose.at(0)[:3], 1), film.t, 0.3)
        film.sheets.append(other)
    middle = LEFT + w + gap / 2, TOP + h + gap / 2
    film.eye.to((*middle, 860 / (2 * h + gap)), film.t, 1.3)
    film.wait(2.9)


def ending(film):
    for sheet in film.sheets:
        x, y, k, alpha = sheet.pose.at(film.t)
        sheet.pose.to((x, y, k, 0), film.t, 0.35)
    film.hush()
    film.wait(0.3)

    def draw(out, t, left):
        name(out, t, left, 508, 470, "github.com/jk-avanade/AvaCodeStats")
        come = ease_out(span(t, 0.9, 1.4)) * ease_out(left / 0.3)
        write(out, "GitHub Copilot  \u00b7  Claude Code  \u00b7  Codex  \u00b7  Antigravity  \u00b7  Grok Bot", REG, 32, W / 2, 740, SOFT, come, anchor="middle")
    film.layer(draw, 3.8)
    film.wait(3.8)


SCENES = [opening, question, ring, alerts, popup, dashboard, limits, starred, burn, quota, pace, profiles, cost, tokens, keyboard, size, settings, looks, ending]
SHORT = [opening, ring, popup, dashboard, starred, burn, quota, pace, profiles, looks, ending]  # for the GIF


def direct(scenes):
    film = Film()
    film.scenes = {}
    for scene in scenes:
        film.scenes[scene.__name__] = [film.t]
        scene(film)
        film.scenes[scene.__name__].append(film.t)
    return film


def option(flag):
    """What follows a flag on the command line, or nothing."""
    return sys.argv[sys.argv.index(flag) + 1:] if flag in sys.argv else None


reel = Reel(sys.argv[1] if len(sys.argv) > 1 else "artifacts/tour")

if __name__ == "__main__":
    film = direct(SCENES)
    if still := option("--still"):
        Image.fromarray(film.picture(float(still[0]))).save(still[1])
    elif sheet := option("--sheet"):
        names = sheet[1:] or list(film.scenes)
        a, b = film.scenes[names[0]][0], film.scenes[names[-1]][1]
        count = 24 if sheet[1:] else 60
        contact_sheet(film, sheet[0], [lerp(a, b, (n + 0.5) / count) for n in range(count)])
        print("\n".join(f"{scene:<10} {start:5.1f} to {end:5.1f}" for scene, (start, end) in film.scenes.items()))
    else:
        docs = Path(__file__).resolve().parent.parent / "docs"
        encode(partial(direct, SCENES), docs / "tour.mp4")
        gif = docs / "tour.gif"  # GitHub plays a GIF in the README, not an MP4 from the repository
        encode_gif(partial(direct, SHORT), gif, GIF_WIDTH, GIF_FPS)
        if gif.stat().st_size > 10_000_000:
            sys.exit("tour.gif is over 10 MB. GitHub sends a file that large without saying that it is a GIF. Lower GIF_FPS or shorten SHORT.")
