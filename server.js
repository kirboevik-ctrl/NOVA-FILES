const express = require("express");
const multer = require("multer");
const fs = require("fs");
const path = require("path");
const crypto = require("crypto");

const app = express();
const PORT = process.env.PORT || 3000;
const DATA_DIR = process.env.DATA_DIR || path.join(__dirname, "data");
const FILE_DIR = path.join(DATA_DIR, "uploads");
const DB_FILE = path.join(DATA_DIR, "database.json");
const ADMIN_PASSWORD = process.env.ADMIN_PASSWORD || "";
const MAX_MB = Math.max(1, Number(process.env.MAX_UPLOAD_MB || 500));

fs.mkdirSync(FILE_DIR, { recursive: true });
if (!fs.existsSync(DB_FILE)) fs.writeFileSync(DB_FILE, JSON.stringify({ files: [], reviews: [] }, null, 2));

function readDb() {
  try { return JSON.parse(fs.readFileSync(DB_FILE, "utf8")); }
  catch { return { files: [], reviews: [] }; }
}
function writeDb(db) {
  const temp = DB_FILE + ".tmp";
  fs.writeFileSync(temp, JSON.stringify(db, null, 2));
  fs.renameSync(temp, DB_FILE);
}
function safeName(name) {
  return path.basename(name).replace(/[^\p{L}\p{N}._ ()-]/gu, "_").slice(0, 150) || "archive.zip";
}
function admin(req) {
  const supplied = req.get("x-admin-password") || req.body?.adminPassword || "";
  return !!ADMIN_PASSWORD && supplied === ADMIN_PASSWORD;
}
function publicFile(f) {
  return { id: f.id, name: f.name, size: f.size, uploadedAt: f.uploadedAt, downloads: f.downloads || 0 };
}

app.use(express.json({ limit: "32kb" }));
app.use(express.static(path.join(__dirname, "public")));

const storage = multer.diskStorage({
  destination: (_req, _file, cb) => cb(null, FILE_DIR),
  filename: (_req, _file, cb) => cb(null, crypto.randomUUID() + ".zip")
});
const upload = multer({
  storage,
  limits: { fileSize: MAX_MB * 1024 * 1024, files: 1 },
  fileFilter: (_req, file, cb) => {
    if (!file.originalname.toLowerCase().endsWith(".zip")) return cb(new Error("Можно загружать только ZIP-архивы."));
    cb(null, true);
  }
});

app.get("/api/files", (_req, res) => {
  const db = readDb();
  res.json(db.files.slice().sort((a,b) => new Date(b.uploadedAt) - new Date(a.uploadedAt)).map(publicFile));
});

app.post("/api/upload", upload.single("archive"), (req, res) => {
  if (!req.file) return res.status(400).json({ error: "Выберите ZIP-архив." });
  const fd = fs.openSync(req.file.path, "r");
  const sig = Buffer.alloc(4);
  fs.readSync(fd, sig, 0, 4, 0);
  fs.closeSync(fd);
  // ZIP local file header, empty archive EOCD, or spanning signature.
  const valid = sig.toString("hex") === "504b0304" || sig.toString("hex") === "504b0506" || sig.toString("hex") === "504b0708";
  if (!valid) {
    fs.unlinkSync(req.file.path);
    return res.status(400).json({ error: "Файл не похож на ZIP-архив." });
  }
  const db = readDb();
  const item = {
    id: path.basename(req.file.filename, ".zip"),
    name: safeName(req.file.originalname),
    size: req.file.size,
    uploadedAt: new Date().toISOString(),
    downloads: 0
  };
  db.files.push(item);
  writeDb(db);
  res.status(201).json(publicFile(item));
});

app.get("/api/files/:id/download", (req, res) => {
  const db = readDb();
  const item = db.files.find(f => f.id === req.params.id);
  if (!item) return res.status(404).send("Архив не найден.");
  const diskPath = path.join(FILE_DIR, item.id + ".zip");
  if (!fs.existsSync(diskPath)) return res.status(404).send("Файл отсутствует на сервере.");
  item.downloads = (item.downloads || 0) + 1;
  writeDb(db);
  res.download(diskPath, item.name);
});

app.delete("/api/files/:id", (req, res) => {
  if (!admin(req)) return res.status(401).json({ error: "Удаление доступно только владельцу сайта. Укажите пароль администратора." });
  const db = readDb();
  const index = db.files.findIndex(f => f.id === req.params.id);
  if (index < 0) return res.status(404).json({ error: "Архив не найден." });
  const [item] = db.files.splice(index, 1);
  const diskPath = path.join(FILE_DIR, item.id + ".zip");
  if (fs.existsSync(diskPath)) fs.unlinkSync(diskPath);
  writeDb(db);
  res.json({ ok: true });
});

app.get("/api/reviews", (_req, res) => {
  const db = readDb();
  res.json(db.reviews.slice().sort((a,b) => new Date(b.createdAt) - new Date(a.createdAt)));
});
app.post("/api/reviews", (req, res) => {
  const name = String(req.body.name || "Гость").trim().slice(0, 40);
  const text = String(req.body.text || "").trim().slice(0, 1000);
  const rating = Number(req.body.rating);
  if (!text || !Number.isInteger(rating) || rating < 1 || rating > 5)
    return res.status(400).json({ error: "Укажите отзыв и оценку от 1 до 5." });
  const db = readDb();
  const review = { id: crypto.randomUUID(), name: name || "Гость", text, rating, createdAt: new Date().toISOString() };
  db.reviews.push(review);
  writeDb(db);
  res.status(201).json(review);
});

app.use((err, _req, res, _next) => {
  if (err instanceof multer.MulterError && err.code === "LIMIT_FILE_SIZE")
    return res.status(413).json({ error: `Файл слишком большой. Лимит: ${MAX_MB} МБ.` });
  res.status(400).json({ error: err.message || "Не удалось обработать запрос." });
});

app.listen(PORT, () => console.log(`NOVA FILES запущен: http://localhost:${PORT}`));
