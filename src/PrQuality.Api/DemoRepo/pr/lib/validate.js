function validateQuestion(q) {
  if (!q || typeof q.text !== 'string' || q.text.trim() === '') return 'Thiếu nội dung câu hỏi';
  return null;
}

function validateGroup(g) {
  if (!g || typeof g.title !== 'string' || g.title.trim() === '') return 'Thiếu tên nhóm';
  if (g.title.length > 120) return 'Tên nhóm quá dài';
  return null;
}

module.exports = { validateQuestion, validateGroup };
