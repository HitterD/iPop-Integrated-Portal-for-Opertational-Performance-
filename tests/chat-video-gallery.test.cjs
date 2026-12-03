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
