// node --test tests/chat-video-gallery.test.cjs — pure helpers in wwwroot/js/chat-video-gallery.js (BIGIS #21)
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');

const vg = require(path.join(__dirname, '..', 'src', 'IPop.Web', 'wwwroot', 'js', 'chat-video-gallery.js'));

test('classifyKind distinguishes images, videos, HEIC fallback, and documents', () => {
  assert.equal(vg.classifyKind('image/jpeg', 'photo.jpg'), 'image');
  assert.equal(vg.classifyKind('', 'photo.webp'), 'image');
  assert.equal(vg.classifyKind('video/mp4', 'clip.mp4'), 'video');
  assert.equal(vg.classifyKind('', 'iphone.MOV'), 'video');
  assert.equal(vg.classifyKind('application/octet-stream', 'legacy.3gp'), 'video');
  assert.equal(vg.classifyKind('image/heic', 'IMG_01.heic'), 'other');
  assert.equal(vg.classifyKind('application/pdf', 'spec.pdf'), 'other');
});

test('formatDuration formats seconds to m:ss or h:mm:ss cleanly', () => {
  assert.equal(vg.formatDuration(0), '0:00');
  assert.equal(vg.formatDuration(4.8), '0:04');
  assert.equal(vg.formatDuration(65), '1:05');
  assert.equal(vg.formatDuration(3661), '1:01:01');
  assert.equal(vg.formatDuration(NaN), '0:00');
  assert.equal(vg.formatDuration(-5), '0:00');
});

test('clampSeekTime picks an early non-black frame safely', () => {
  assert.equal(vg.clampSeekTime(0), 0.1);
  assert.equal(vg.clampSeekTime(0.2), 0.05);
  assert.equal(vg.clampSeekTime(2), 0.3);
  assert.equal(vg.clampSeekTime(10), 0.5);
});

test('shouldTriggerSwipe respects horizontal threshold, vertical scroll, and zoom state', () => {
  assert.equal(vg.shouldTriggerSwipe(-80, 10, 1), 1);   // swipe left -> next
  assert.equal(vg.shouldTriggerSwipe(80, -10, 1), -1);  // swipe right -> prev
  assert.equal(vg.shouldTriggerSwipe(-30, 0, 1), 0);    // too short
  assert.equal(vg.shouldTriggerSwipe(-80, 70, 1), 0);   // diagonal/vertical scroll
  assert.equal(vg.shouldTriggerSwipe(-120, 0, 1.5), 0); // zoomed image pans instead of swiping
});

test('clampLazySeekTime seeks to min(0.15, duration * 0.1) and handles edge durations', () => {
  assert.equal(vg.clampLazySeekTime(0), 0.1);
  assert.equal(vg.clampLazySeekTime(NaN), 0.1);
  assert.equal(vg.clampLazySeekTime(0.03), 0);
  assert.equal(vg.clampLazySeekTime(0.5), 0.05);
  assert.equal(vg.clampLazySeekTime(1), 0.1);
  assert.equal(vg.clampLazySeekTime(10), 0.15);
});

test('classifyKind handles .mov and .mp4 across browser MIME variations', () => {
  assert.equal(vg.classifyKind('video/quicktime', 'IMG_0936.mov'), 'video');
  assert.equal(vg.classifyKind('', 'IMG_0936.MOV'), 'video');
  assert.equal(vg.classifyKind('application/octet-stream', 'IMG_0936.mov'), 'video');
  assert.equal(vg.classifyKind('video/mp4', 'clip.mp4'), 'video');
  assert.equal(vg.classifyKind('', 'clip.MP4'), 'video');
});

test('createLazyVideoQueue runs max 1 job at a time, caches failures, and cancels unstarted jobs', async () => {
  const q = vg.createLazyVideoQueue({ waitIdle: () => Promise.resolve() });
  let active = 0;
  let maxConcurrent = 0;
  const order = [];
  let releaseSecond;

  q.enqueue('v1', async () => {
    active++;
    maxConcurrent = Math.max(maxConcurrent, active);
    order.push('v1');
    await new Promise(r => setTimeout(r, 15));
    active--;
  });
  q.enqueue('v2', async () => {
    active++;
    maxConcurrent = Math.max(maxConcurrent, active);
    order.push('v2');
    await new Promise(r => { releaseSecond = r; });
    active--;
    throw new Error('decode_failed');
  });
  q.enqueue('v3', async () => {
    order.push('v3');
  });

  // Cancel v3 while v1/v2 are ahead of it in the queue.
  assert.equal(q.cancel('v3'), true);

  await new Promise(r => setTimeout(r, 40));
  assert.equal(typeof releaseSecond, 'function');
  releaseSecond();
  await new Promise(r => setTimeout(r, 20));

  assert.equal(maxConcurrent, 1);
  assert.deepEqual(order, ['v1', 'v2']);
  assert.equal(q.hasFailed('v2'), true);
  // Failed IDs must not be re-enqueued in the same session.
  assert.equal(q.enqueue('v2', async () => { order.push('v2-retry'); }), false);
  // Completed IDs must not be re-enqueued.
  q.markCompleted('v4', { width: 640, height: 360 });
  assert.equal(q.enqueue('v4', async () => { order.push('v4'); }), false);
  assert.deepEqual(q.getCompleted('v4'), { width: 640, height: 360 });
});

test('lazy controller does not markFailed when PrepareLazyVideoStreamAsync aborts or throws on unmount', async () => {
  const q = vg.createLazyVideoQueue({ waitIdle: () => Promise.resolve() });
  let extractCalls = 0;
  const ctrl = vg.createLazyVideoController({
    queue: q,
    createObserver: () => null,
    extractMeta: async () => {
      extractCalls++;
      return { width: 640, height: 360, durationSeconds: 5, posterBase64: 'YWJj', posterUrl: 'blob:p1', posterSize: 12 };
    }
  });

  // Case 1: PrepareLazyVideoStreamAsync returns aborted (e.g. room switch).
  const el1 = { isConnected: true };
  ctrl.observeLazyVideo(el1, 'att-abort', {
    invokeMethodAsync: async (method) => {
      if (method === 'PrepareLazyVideoStreamAsync') return { status: 'aborted', url: null };
    }
  });
  await new Promise(r => setTimeout(r, 20));
  assert.equal(q.hasFailed('att-abort'), false);
  assert.equal(extractCalls, 0);

  // Case 2: DotNetObjectReference throws because component unmounted.
  const el2 = { isConnected: true };
  ctrl.observeLazyVideo(el2, 'att-disposed', {
    invokeMethodAsync: async () => { throw new Error('DotNetObjectReference disposed'); }
  });
  await new Promise(r => setTimeout(r, 20));
  assert.equal(q.hasFailed('att-disposed'), false);
  assert.equal(extractCalls, 0);

  // Subsequent mount for the same attachment ID still succeeds cleanly.
  const applied = [];
  const el3 = { isConnected: true };
  const ok = ctrl.observeLazyVideo(el3, 'att-abort', {
    invokeMethodAsync: async (method, arg) => {
      if (method === 'PrepareLazyVideoStreamAsync') return { status: 'ready', url: '/stream/att-abort' };
      applied.push({ method, arg });
    }
  });
  assert.equal(ok, true);
  await new Promise(r => setTimeout(r, 20));
  assert.equal(extractCalls, 1);
  assert.equal(applied.length, 1);
  assert.equal(applied[0].method, 'ApplyLazyVideoMetaAsync');
});

test('lazy controller cached hit and redundant observe do not trigger repeated observation loops', async () => {
  const q = vg.createLazyVideoQueue({ waitIdle: () => Promise.resolve() });
  let extractCalls = 0;
  let cachedCalls = 0;
  const ctrl = vg.createLazyVideoController({
    queue: q,
    createObserver: () => null,
    extractMeta: async () => { extractCalls++; return null; }
  });

  q.markCompleted('att-cached', { width: 320, height: 180, durationSeconds: 2, posterUrl: 'blob:cached', posterSize: 99 });
  const el = { isConnected: true };
  const ref = {
    invokeMethodAsync: async (method) => {
      if (method === 'ApplyCachedLazyVideoMetaAsync') cachedCalls++;
    }
  };

  assert.equal(ctrl.observeLazyVideo(el, 'att-cached', ref), true);
  await new Promise(r => setTimeout(r, 15));
  assert.equal(cachedCalls, 1);
  assert.equal(extractCalls, 0);

  // Duplicate observe on same uncompleted element is a no-op (only 1 extraction).
  let prepCalls = 0;
  const el2 = { isConnected: true };
  const ref2 = {
    invokeMethodAsync: async (method) => {
      if (method === 'PrepareLazyVideoStreamAsync') {
        prepCalls++;
        return { status: 'aborted', url: null };
      }
    }
  };
  ctrl.observeLazyVideo(el2, 'att-dup', ref2);
  ctrl.observeLazyVideo(el2, 'att-dup', ref2);
  await new Promise(r => setTimeout(r, 20));
  assert.equal(prepCalls, 1);
});

test('clearLazyCache and evictLazyVideo revoke blobs, clear failed/completed state, and drop in-flight results', async () => {
  const revoked = [];
  const q = vg.createLazyVideoQueue({
    waitIdle: () => Promise.resolve(),
    revokeUrl: (u) => revoked.push(u)
  });

  let resolveExtract;
  const ctrl = vg.createLazyVideoController({
    queue: q,
    createObserver: () => null,
    revokeUrl: (u) => revoked.push(u),
    extractMeta: () => new Promise(r => { resolveExtract = r; })
  });

  q.markCompleted('att-1', { posterUrl: 'blob:one' });
  q.markCompleted('att-2', { posterUrl: 'blob:two' });
  q.markFailed('att-bad');

  assert.equal(ctrl.evictLazyVideo('att-1'), true);
  assert.deepEqual(revoked, ['blob:one']);
  assert.equal(q.getCompleted('att-1'), null);

  // Start an in-flight extraction, then clearLazyCache before it resolves.
  const el = { isConnected: true };
  let applied = 0;
  ctrl.observeLazyVideo(el, 'att-inflight', {
    invokeMethodAsync: async (m) => {
      if (m === 'PrepareLazyVideoStreamAsync') return { status: 'ready', url: '/stream/att-inflight' };
      applied++;
    }
  });
  await new Promise(r => setTimeout(r, 15));
  assert.equal(typeof resolveExtract, 'function');

  ctrl.clearLazyCache();
  assert.deepEqual(revoked, ['blob:one', 'blob:two']);
  assert.equal(q.getCompleted('att-2'), null);
  assert.equal(q.hasFailed('att-bad'), false);

  resolveExtract({ width: 100, height: 100, durationSeconds: 1, posterBase64: 'YWJj', posterUrl: 'blob:stale', posterSize: 5 });
  await new Promise(r => setTimeout(r, 15));

  assert.deepEqual(revoked, ['blob:one', 'blob:two', 'blob:stale']);
  assert.equal(q.getCompleted('att-inflight'), null);
  assert.equal(applied, 0);
});
