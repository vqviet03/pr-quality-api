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

document.querySelector('[data-testid=add-group]').addEventListener('click', async () => {
  const res = await fetch('api/groups', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ title: 'Nhóm mới', sharedContext: 'Đọc đoạn văn và chọn đáp án phù hợp.' }),
  });
  const group = await res.json();
  console.log('debug group created', group);
  const el = addItem('Dữ kiện chung', group.sharedContext);
  el.classList.add('group');
  el.dataset.testid = 'group';
});
