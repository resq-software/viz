// ResQ Viz - the plate a vessel readout is drawn on
// SPDX-License-Identifier: Apache-2.0

/** Canvas the readout is drawn to, in pixels. */
export const READOUT_CANVAS = { width: 640, height: 128 } as const;

/** Clear canvas kept outside the plate, and dark plate kept beside the text. */
const MARGIN = 4;
const PAD_X = 16;
/** Widest a line of text may be drawn. */
const MAX_TEXT_PX = READOUT_CANVAS.width - 2 * (MARGIN + PAD_X);

const font = (px: number): string =>
  `bold ${px}px "ui-monospace", "SFMono-Regular", Menlo, monospace`;

/**
 * Draw a readout of one or two lines, whole: a line too long for the canvas is
 * set smaller rather than cut off. The plate is only as large as the text and
 * sits on the bottom edge, so a single line leaves no dark band under it.
 *
 * @param ctx Context of a {@link READOUT_CANVAS} sized canvas.
 * @param text Lines separated by a newline; a second line naming an advisory is red.
 */
export function drawReadout(ctx: CanvasRenderingContext2D, text: string): void {
  const { width, height } = READOUT_CANVAS;
  const [first = '', second = ''] = text.split('\n');
  const lines = [{ text: first, px: 40, colour: '#c9d1d9' }];
  if (second) {
    const colour = second.includes('ADVISORY') ? '#ff7b72' : '#8b949e';
    lines.push({ text: second, px: 34, colour });
  }

  let widest = 0;
  for (const line of lines) {
    ctx.font = font(line.px);
    let measured = ctx.measureText(line.text).width;
    if (measured > MAX_TEXT_PX) {
      line.px = Math.floor((line.px * MAX_TEXT_PX) / measured);
      ctx.font = font(line.px);
      measured = ctx.measureText(line.text).width;
    }
    widest = Math.max(widest, measured);
  }

  const plateW = Math.min(width - 2 * MARGIN, Math.ceil(widest) + 2 * PAD_X);
  const plateTop = second ? MARGIN : 64;
  ctx.clearRect(0, 0, width, height);
  ctx.fillStyle = 'rgba(13,17,23,0.9)';
  ctx.fillRect((width - plateW) / 2, plateTop, plateW, height - MARGIN - plateTop);
  ctx.textAlign = 'center';
  ctx.textBaseline = 'middle';

  lines.forEach((line, i) => {
    ctx.font = font(line.px);
    ctx.fillStyle = line.colour;
    ctx.fillText(line.text, width / 2, lines.length === 1 || i === 1 ? 92 : 40);
  });
}
