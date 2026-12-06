const assert = require('node:assert/strict');
const LiveDictation = require('../src/helpers/liveDictation');

function sink() {
  const writes = [];
  const input = { writes, lostFocus: false, liveInput: async (action, id, text) => {
    if (action !== 'write') return 1;
    if (input.lostFocus) return 0;
    writes.push(text);
    return text.length;
  } };
  return input;
}

(async () => {
  let input = sink();
  let session = new LiveDictation(input, 'first');
  session.append('第一句。');
  await session.queue;
  assert.deepEqual(input.writes, ['第一句。']);
  session.append('第一句。');
  session.append('第一句。第二句。');
  assert.deepEqual(await session.finish('第一句。第二句。最后半句'), { complete: true });
  assert.deepEqual(input.writes, ['第一句。', '第二句。', '最后半句']);

  input = sink();
  session = new LiveDictation(input, 'mismatch');
  session.append('第一句。');
  assert.deepEqual(await session.finish('第一句，后续文字'), { complete: false });
  assert.deepEqual(input.writes, ['第一句。']);

  input = sink();
  session = new LiveDictation(input, 'focus');
  session.append('第一句。');
  await session.queue;
  input.lostFocus = true;
  session.append('第一句。第二句。');
  assert.deepEqual(await session.finish('第一句。第二句。尾句'), { complete: false });
  assert.deepEqual(input.writes, ['第一句。']);

  input = sink();
  session = new LiveDictation(input, 'cancel');
  session.append('不要插入');
  session.cancel();
  await session.queue;
  assert.deepEqual(input.writes, []);
  console.log('PASS: input before finish, repeated confirmations, final tail, changed results, focus loss and cancellation.');
})().catch(error => { console.error(error); process.exitCode = 1; });
