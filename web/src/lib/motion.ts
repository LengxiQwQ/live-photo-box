export const reducedMotion = () =>
  typeof window !== 'undefined' &&
  (matchMedia('(prefers-reduced-motion: reduce)').matches || new URLSearchParams(location.search).get('motion') === 'reduce');
export const isMobile = () => typeof matchMedia !== 'undefined' && matchMedia('(max-width: 767px)').matches;
export const clamp = (v: number, a = 0, b = 1) => Math.min(b, Math.max(a, v));
export const lerp = (a: number, b: number, t: number) => a + (b - a) * t;
/** Maps p from [a,b] to [0,1], clamped. */
export const range = (p: number, a: number, b: number) => clamp((p - a) / (b - a));
export const ease = {
  out: (t: number) => 1 - (1 - t) ** 3,
  inOut: (t: number) => (t < 0.5 ? 4 * t * t * t : 1 - (-2 * t + 2) ** 3 / 2),
  expoOut: (t: number) => (t === 1 ? 1 : 1 - 2 ** (-10 * t)),
};

/** Runs cb on every animation frame while el is in (or near) the viewport. */
export function whileVisible(el: Element, cb: (t: number) => void, margin = '20%') {
  let raf = 0;
  let on = false;
  const loop = (t: number) => {
    cb(t);
    raf = requestAnimationFrame(loop);
  };
  const io = new IntersectionObserver(
    ([e]) => {
      if (e.isIntersecting && !on) {
        on = true;
        raf = requestAnimationFrame(loop);
      } else if (!e.isIntersecting && on) {
        on = false;
        cancelAnimationFrame(raf);
      }
    },
    { rootMargin: margin },
  );
  io.observe(el);
  return () => {
    io.disconnect();
    cancelAnimationFrame(raf);
  };
}
