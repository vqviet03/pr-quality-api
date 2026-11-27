const test = require('node:test');
const assert = require('node:assert');
const { validateQuestion } = require('../lib/validate');

test('từ chối câu hỏi rỗng', () => {
  assert.strictEqual(validateQuestion({ text: '' }), 'Thiếu nội dung câu hỏi');
});
