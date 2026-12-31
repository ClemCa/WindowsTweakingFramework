import type { RGBAImage } from "clemtui";

// One pixel per half block for the initials. Typeset the rest in the
// terminal font so counters and descenders survive even in a short banner.
const words = [
  { initial: [17, 17, 21, 21, 10], advance: 6, tail: "indows" },
  { initial: [31, 4, 4, 4, 4], advance: 4, tail: "weaking" },
  { initial: [31, 16, 30, 16, 16], advance: 2, tail: "ramework" },
];
const gap = 4;
const markWidth = words.reduce((width, word) => width + word.advance + word.tail.length + gap, -gap);
type Banner = RGBAImage & { labels: { x: number; y: number; text: string }[] };

export function skyline(columns: number, rows: number, phase: number): Banner {
  const width = columns, height = rows * 2;
  const data = new Uint8ClampedArray(width * height * 4);
  const left = Math.floor((width - markWidth) / 2);
  const baseline = Math.floor((rows + 1) / 2);
  const lettering = left >= 2 && rows >= 3;
  const sun = lettering ? Math.min(width - 4, Math.max(width * .76, left + markWidth + 8)) : width * .76;
  for (let x = 0; x < width; x++) {
    const distance = Math.max(0, left - x, x - left - markWidth);
    const shade = lettering ? Math.max(0, 1 - distance / 9) : 0;
    const tower = Math.floor(x / 4);
    const roof = .68 + .22 * Math.sin(tower * 23) ** 2;
    for (let y = 0; y < height; y++) {
      const t = y / height;
      const d = Math.hypot(x - sun, y - height * .59) / height;
      const light = Math.exp(-d * 2.7);
      let r = 28 + 146 * t + 220 * light;
      let g = 22 + 39 * t + 130 * light;
      let b = 73 + 116 * t + 26 * Math.sin(x / width * Math.PI);
      if (d < .23) [r, g, b] = [255, 242 - t * 38, 166];
      else if (t < .45 && (x * 223 + y * 577) % 941 === 0) [r, g, b] = [230, 219, 255];
      if (t > .68 + .07 * Math.sin(x / 4) + .09 * Math.cos(x / 8))
        [r, g, b] = [76 + light * 140, 50 + light * 70, 127];
      if (t > roof && x % 4 < 3) {
        const lit = x % 2 === 0 && (tower + y + phase) % 4 === 0;
        [r, g, b] = lit ? [255, 177, 108] : [21, 22, 57];
      }
      data.set([r * (1 - .62 * shade), g * (1 - .65 * shade), b * (1 - .36 * shade), 255], (y * width + x) * 4);
    }
  }
  const labels: Banner["labels"] = [];
  let start = left;
  if (lettering) for (const { initial, advance, tail } of words) {
    initial.forEach((bits, y) => {
      for (let x = 0; x < 5; x++) {
        if (bits & (16 >> x)) data.set([255, 249, 224, 255], ((baseline * 2 - 3 + y) * width + start + x) * 4);
      }
    });
    labels.push({ x: start + advance, y: baseline, text: tail });
    start += advance + tail.length + gap;
  }
  return { width, height, data, labels };
}
