const $ = (id) => document.getElementById(id);
const fileList = $("fileList");
const toast = $("toast");
let pendingDelete = null;
let toastTimer;
function notify(message) {
  toast.textContent = message; toast.classList.add("show");
  clearTimeout(toastTimer); toastTimer = setTimeout(() => toast.classList.remove("show"), 2600);
}
function formatSize(bytes) {
  if (bytes < 1024) return bytes + " Б";
  const units = ["КБ","МБ","ГБ","ТБ"]; let n = bytes / 1024, i = 0;
  while (n >= 1024 && i < units.length - 1) { n /= 1024; i++; }
  return n.toLocaleString("ru-RU", { maximumFractionDigits: 1 }) + " " + units[i];
}
function formatDate(value) {
  return new Intl.DateTimeFormat("ru-RU", { dateStyle: "medium", timeStyle: "short" }).format(new Date(value));
}
async function api(url, options = {}) {
  const response = await fetch(url, options);
  const data = response.headers.get("content-type")?.includes("application/json") ? await response.json() : null;
  if (!response.ok) throw new Error(data?.error || "Произошла ошибка.");
  return data;
}
async function loadFiles() {
  try {
    const files = await api("/api/files");
    $("fileCount").textContent = `${files.length} ${files.length === 1 ? "файл" : files.length >= 2 && files.length <= 4 ? "файла" : "файлов"}`;
    if (!files.length) {
      fileList.innerHTML = '<div class="empty"><div class="empty-icon">▤</div><b>Пока здесь пусто</b><span>Загрузи первый ZIP-архив — он появится здесь.</span></div>';
      return;
    }
    fileList.innerHTML = files.map(f => `
      <article class="file-row">
        <div class="file-main"><div class="zip-icon">ZIP</div><div class="file-info">
          <div class="file-name">${escapeHtml(f.name)}</div>
          <div class="file-meta"><span>${formatSize(f.size)}</span><span>${formatDate(f.uploadedAt)}</span><span>Скачиваний: ${f.downloads || 0}</span></div>
        </div></div>
        <div class="file-actions">
          <button class="action-btn download-btn" data-action="download" data-id="${f.id}">↓ Скачать</button>
          <button class="action-btn copy-btn" data-action="copy" data-id="${f.id}">↗ Ссылка</button>
          <button class="action-btn delete-btn" data-action="delete" data-id="${f.id}">× Удалить</button>
        </div>
      </article>`).join("");
  } catch (e) { fileList.innerHTML = `<div class="empty">${escapeHtml(e.message)}</div>`; }
}
function escapeHtml(value) {
  return String(value).replace(/[&<>"']/g, c => ({ "&":"&amp;", "<":"&lt;", ">":"&gt;", '"':"&quot;", "'":"&#39;" }[c]));
}
$("chooseBtn").addEventListener("click", () => $("fileInput").click());
$("fileInput").addEventListener("change", async e => {
  const file = e.target.files[0]; if (!file) return;
  if (!file.name.toLowerCase().endsWith(".zip")) { notify("Можно загрузить только ZIP-архив."); e.target.value = ""; return; }
  $("uploadStatus").textContent = `Загрузка ${file.name}…`;
  const form = new FormData(); form.append("archive", file);
  try {
    await api("/api/upload", { method: "POST", body: form });
    $("uploadStatus").textContent = "Архив успешно загружен.";
    notify("Архив добавлен в библиотеку."); await loadFiles();
  } catch (err) { $("uploadStatus").textContent = err.message; }
  e.target.value = "";
});
fileList.addEventListener("click", async e => {
  const btn = e.target.closest("button[data-action]"); if (!btn) return;
  const { action, id } = btn.dataset;
  if (action === "download") { window.location.href = `/api/files/${encodeURIComponent(id)}/download`; return; }
  if (action === "copy") {
    const url = `${location.origin}/api/files/${encodeURIComponent(id)}/download`;
    try { await navigator.clipboard.writeText(url); notify("Ссылка скопирована."); }
    catch { prompt("Скопируй ссылку:", url); }
    return;
  }
  if (action === "delete") { pendingDelete = id; $("adminPassword").value = ""; $("deleteStatus").textContent = ""; $("adminDialog").showModal(); }
});
$("cancelDelete").addEventListener("click", () => $("adminDialog").close());
$("confirmDelete").addEventListener("click", async () => {
  if (!pendingDelete) return;
  try {
    await api(`/api/files/${encodeURIComponent(pendingDelete)}`, { method: "DELETE", headers: { "x-admin-password": $("adminPassword").value } });
    $("adminDialog").close(); notify("Архив удалён."); pendingDelete = null; await loadFiles();
  } catch (e) { $("deleteStatus").textContent = e.message; }
});
async function loadReviews() {
  try {
    const reviews = await api("/api/reviews");
    $("reviewList").innerHTML = reviews.length ? reviews.map(r => `
      <article class="review-card"><div class="review-head"><span class="review-author">${escapeHtml(r.name)}</span><span class="review-date">${formatDate(r.createdAt)}</span></div>
      <div class="stars">${"★".repeat(r.rating)}${"☆".repeat(5-r.rating)}</div><div class="review-text">${escapeHtml(r.text).replace(/\n/g,"<br>")}</div></article>`).join("") : '<div class="empty small">Пока нет отзывов. Будь первым!</div>';
  } catch { $("reviewList").innerHTML = '<div class="empty small">Не удалось загрузить отзывы.</div>'; }
}
$("reviewForm").addEventListener("submit", async e => {
  e.preventDefault(); $("reviewStatus").textContent = "";
  try {
    await api("/api/reviews", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({
      name: $("reviewName").value, rating: Number($("reviewRating").value), text: $("reviewText").value
    })});
    $("reviewText").value = ""; notify("Спасибо за отзыв!"); await loadReviews();
  } catch (err) { $("reviewStatus").textContent = err.message; }
});
loadFiles(); loadReviews();
