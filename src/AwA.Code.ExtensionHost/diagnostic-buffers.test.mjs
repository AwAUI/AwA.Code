import assert from 'node:assert/strict';
import { test } from 'node:test';
import { DiagnosticTextTail, RecentDiagnostics } from './diagnostic-buffers.ts';

test('retains the newest diagnostics in order after sustained traffic', () => {
  const recent = new RecentDiagnostics(128);
  for (let i = 0; i < 100_000; ++i) recent.push({ i });
  const retained = recent.snapshot();
  assert.equal(retained.length, 128);
  assert.equal(retained[0].i, 99_872);
  assert.equal(retained.at(-1).i, 99_999);
  assert.equal(recent.dropped, 99_872);
});

test('does not retain mutable object graphs or over-budget data', () => {
  const recent = new RecentDiagnostics(5, 96, 48);
  const source = { msg: 'valid' };
  recent.push(source);
  source.msg = 'updated';
  const circular = {};
  circular.circular = circular;
  recent.push(circular);
  recent.push({ msg: 'x'.repeat(1_000_000) });
  assert.deepEqual(recent.snapshot(), [{ msg: 'valid' }]);
  assert.equal(recent.dropped, 2);
  for (let i = 0; i < 5; i++) recent.push({ msg: 'x'.repeat(28), i });
  assert.deepEqual(recent.snapshot().map(e => e.i), [3, 4]);
});

test('stream text is bounded by both slots and UTF-16 units', () => {
  const tail = new DiagnosticTextTail();
  for (let i = 0; i < 2000; i++) tail.append('a');
  assert.equal(tail.text(), 'a'.repeat(1024));
  tail.append('😀' + 'x'.repeat(65_535));
  assert.equal(tail.text().length, 65_535);
  assert.equal(tail.text().charAt(0), 'x');
  tail.append('latest');
  assert.equal(tail.text(), 'x'.repeat(65_530) + 'latest');
});
