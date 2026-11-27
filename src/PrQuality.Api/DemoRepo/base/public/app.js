const items = document.getElementById('items');

function addItem(label, text) {
  const el = document.createElement('div');
  el.className = 'item';
  el.innerHTML = `<small>${label}</small><span>${text}</span>`;
  items.appendChild(el);
  return el;
}

document.querySelector('[data-testid=add-question]').addEventListener('click', () => {
  addItem(`Câu ${items.children.length + 1} · Trắc nghiệm`, 'Nhập nội dung câu hỏi…');
});
