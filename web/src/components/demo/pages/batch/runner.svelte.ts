export type Phase = 'idle' | 'scanning' | 'ready' | 'running' | 'done' | 'stopped';

export interface RunHooks<T> {
  isPending: (item: T) => boolean;
  onStart: (item: T) => void;
  onProgress: (item: T, p: number) => void;
  onDone: (item: T) => void;
  onReset: (item: T) => void;
}

/** Simulated scan + parallel processing used by the merge / split / repair pages. */
export class BatchRunner {
  phase = $state<Phase>('idle');
  scanCount = $state(0);
  scanTotal = $state(0);
  scanElapsed = $state(0);
  elapsed = $state(0);
  private stopFlag = false;
  private clock: ReturnType<typeof setInterval> | undefined;

  busy = $derived(this.phase === 'scanning' || this.phase === 'running');

  scan(total: number, ms = 1600): Promise<void> {
    this.phase = 'scanning';
    this.scanTotal = total;
    this.scanCount = 0;
    this.scanElapsed = 0;
    this.elapsed = 0;
    const t0 = performance.now();
    return new Promise((resolve) => {
      const step = () => {
        const p = Math.min(1, (performance.now() - t0) / ms);
        this.scanCount = Math.round(total * (1 - (1 - p) ** 2));
        this.scanElapsed = (performance.now() - t0) / 1000;
        if (p >= 1) {
          this.phase = 'ready';
          resolve();
        } else setTimeout(step, 45);
      };
      step();
    });
  }

  run<T>(items: T[], hooks: RunHooks<T>, opts: { concurrency?: number; min?: number; max?: number } = {}): Promise<'done' | 'stopped'> {
    const { concurrency = 4, min = 450, max = 1250 } = opts;
    this.phase = 'running';
    this.stopFlag = false;
    const t0 = performance.now();
    clearInterval(this.clock);
    this.clock = setInterval(() => {
      this.elapsed = (performance.now() - t0) / 1000;
    }, 200);
    const queue = items.filter(hooks.isPending);
    return new Promise((resolve) => {
      let active = 0;
      let idx = 0;
      let finished = false;
      const finish = (r: 'done' | 'stopped') => {
        if (finished) return;
        finished = true;
        clearInterval(this.clock);
        this.elapsed = (performance.now() - t0) / 1000;
        this.phase = r;
        resolve(r);
      };
      const processOne = (item: T) =>
        new Promise<void>((res) => {
          hooks.onStart(item);
          const dur = min + Math.random() * (max - min);
          const s0 = performance.now();
          const step = () => {
            const p = (performance.now() - s0) / dur;
            if (this.stopFlag && p < 0.6) {
              hooks.onReset(item);
              res();
              return;
            }
            if (p >= 1) {
              hooks.onDone(item);
              res();
            } else {
              hooks.onProgress(item, p);
              setTimeout(step, 60);
            }
          };
          step();
        });
      const pump = () => {
        if (this.stopFlag) {
          if (active === 0) finish('stopped');
          return;
        }
        while (active < concurrency && idx < queue.length) {
          const it = queue[idx++];
          active++;
          processOne(it).then(() => {
            active--;
            pump();
          });
        }
        if (active === 0 && idx >= queue.length) finish('done');
      };
      pump();
    });
  }

  stop() {
    if (this.phase === 'running') this.stopFlag = true;
  }

  reset() {
    this.stopFlag = true;
    clearInterval(this.clock);
    this.phase = 'idle';
    this.scanCount = 0;
    this.scanTotal = 0;
    this.scanElapsed = 0;
    this.elapsed = 0;
  }
}
