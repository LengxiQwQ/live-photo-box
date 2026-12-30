/** The protagonist photo card shared by the end of the prologue and the start of act one. */
export function cardRect() {
  const vw = window.innerWidth;
  const vh = window.innerHeight;
  const w = vw < 768 ? vw * 0.78 : Math.min(vw * 0.4, 560);
  const h = w * 0.75;
  return { w, h, x: (vw - w) / 2, y: (vh - h) / 2, vw, vh };
}
