const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');

const iz = require(path.join(__dirname, '..', 'src', 'IPop.Web', 'wwwroot', 'js', 'image-zoom.js'));
const vg = require(path.join(__dirname, '..', 'src', 'IPop.Web', 'wwwroot', 'js', 'chat-video-gallery.js'));

test('computeFitScale fits tall 1170x2532 screenshot within stage and caps small images at 1', () => {
  // Stage inside 1040x650 window (minus bar/filmstrip/padding ~ 992x480)
  const fitSmallWin = iz.computeFitScale(992, 480, 1170, 2532);
  assert.ok(fitSmallWin > 0.18 && fitSmallWin < 0.2, `expected ~0.19, got ${fitSmallWin}`);

  // Small image smaller than stage stays at 1:1 (never upscaled on fit)
  assert.equal(iz.computeFitScale(992, 480, 400, 300), 1);
});

test('zoom steps move cleanly relative to natural pixel size', () => {
  const fit = 0.19;
  assert.equal(iz.nextZoomStep(fit, fit), 0.25);
  assert.equal(iz.nextZoomStep(0.75, fit), 1);
  assert.equal(iz.nextZoomStep(1, fit), 1.5);
  assert.equal(iz.nextZoomStep(4, fit), 4);
  assert.equal(iz.prevZoomStep(1, fit), 0.75);
  assert.equal(iz.prevZoomStep(0.25, fit), fit);
});

test('formatZoomState computes crisp layout dimensions and actual-pixel percentages', () => {
  const fit = iz.computeFitScale(1016, 488, 1170, 2532);
  const fitState = iz.formatZoomState(fit, fit, 1170, 2532);
  assert.equal(fitState.isFit, true);
  assert.equal(fitState.isActual, false);
  assert.equal(fitState.isZoomed, false);
  assert.equal(fitState.pct, Math.round(fit * 100));

  const actualState = iz.formatZoomState(1, fit, 1170, 2532);
  assert.equal(actualState.isFit, false);
  assert.equal(actualState.isActual, true);
  assert.equal(actualState.isZoomed, true);
  assert.equal(actualState.pct, 100);
  assert.equal(actualState.width, 1170);
  assert.equal(actualState.height, 2532);
});

test('swipe navigation stays disabled when zoomed image is at 1:1 above fit', () => {
  assert.equal(vg.shouldTriggerSwipe(-120, 0, 1, false), 1);
  assert.equal(vg.shouldTriggerSwipe(-120, 0, 1, true), 0);
});

test('very tall screenshot (1080x20000 in 360x600 stage) fits below 5% without clamping to zoom', () => {
  const fit = iz.computeFitScale(360, 600, 1080, 20000);
  assert.ok(Math.abs(fit - 0.03) < 1e-6, `expected 0.03 fit, got ${fit}`);
  assert.equal(iz.clampScale(fit, fit), fit);

  const fitState = iz.formatZoomState(fit, fit, 1080, 20000);
  assert.equal(fitState.isFit, true);
  assert.equal(fitState.isZoomed, false);
  assert.equal(fitState.isActual, false);
  assert.equal(fitState.pct, 3);
  assert.ok(fitState.width <= 360 && fitState.height <= 600, `got ${fitState.width}x${fitState.height}`);

  const stepUp = iz.nextZoomStep(fit, fit);
  assert.ok(stepUp > fit);
  assert.equal(iz.prevZoomStep(stepUp, fit), fit);

  // Ultra-tall ratio (fit = 0.004) stays non-zoomed and non-zero percentage
  const ultraFit = iz.computeFitScale(300, 400, 1000, 100000);
  const ultraState = iz.formatZoomState(ultraFit, ultraFit, 1000, 100000);
  assert.equal(ultraState.isFit, true);
  assert.equal(ultraState.isZoomed, false);
  assert.ok(ultraState.pct >= 1);
});
