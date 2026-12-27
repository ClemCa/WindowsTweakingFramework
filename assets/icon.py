"""Rebuild the Windows Tweaking Framework icon with Python and Pillow."""
from pathlib import Path
from PIL import Image, ImageDraw


def icon(size):
    # Vector geometry on a 32-unit grid, supersampled for small taskbar sizes.
    scale = size * 8 // 32
    n = 32 * scale
    tile = Image.new("RGBA", (n, n))
    mask = Image.new("L", tile.size)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, n-1, n-1), 8*scale, 255)
    for y in range(n):
        t = y / (n-1)
        tile.paste(tuple(round(a+(b-a)*t) for a,b in zip((86,236,215), (65,154,255))),
                   (0, y, n, y+1))
    tile.putalpha(mask)
    pen = ImageDraw.Draw(tile)
    for x, y in ((12, 10), (20, 22)):
        pen.rounded_rectangle((5*scale,(y-2)*scale,27*scale-1,(y+2)*scale-1),
                              2*scale, (13,32,55))
        pen.ellipse(((x-5)*scale,(y-5)*scale,(x+5)*scale-1,(y+5)*scale-1), (13,32,55))
        pen.ellipse(((x-2)*scale,(y-2)*scale,(x+2)*scale-1,(y+2)*scale-1), "white")
    return tile.resize((size, size), Image.Resampling.LANCZOS)


if __name__ == "__main__":
    sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    images = [icon(s) for s in sizes]
    images[-1].save(Path(__file__).with_name("framework.ico"),
                    sizes=[i.size for i in images], append_images=images[:-1])
