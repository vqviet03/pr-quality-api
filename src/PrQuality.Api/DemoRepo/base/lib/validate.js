function validateQuestion(q) {
  if (!q || typeof q.text !== 'string' || q.text.trim() === '') return 'Thiếu nội dung câu hỏi';
  return null;
}
module.exports = { validateQuestion };
