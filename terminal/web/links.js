// Pi 的 Markdown 回退格式为「带下划线的标题 (网址)」。按字符格定位，避免中文和组合字符造成偏移。
function piLinkAt(term, col, row) {
  const buffer = term.buffer.active;
  const lineAt = y => buffer.getLine(buffer.viewportY + y);
  // Pi 自行换行时会写入缩进和行尾空格，不一定设置 xterm 的 isWrapped 标记。
  const textAt = y => lineAt(y)?.translateToString(true).trimEnd() ?? '';
  const line = lineAt(row);
  if (!line) return;
  if (line.getCell(col)?.getWidth() === 0) col--;
  const text = textAt(row);
  const offset = line.translateToString(false, 0, col).length;
  if (offset >= text.length || /\s/.test(text[offset]) && !line.getCell(col)?.isUnderline()) return;

  let address;
  let pos = 0;
  let y = row;
  if (line.getCell(col)?.isUnderline()) {
    let end = col + 1;
    while (end < term.cols && line.getCell(end)?.isUnderline()) end++;
    address = line.translateToString(true, end).trim();
    if (!address && y + 1 < term.rows) address = textAt(++y).trimStart();
  } else {
    const start = text.lastIndexOf(' ', offset) + 1;
    address = text.slice(start);
    pos = offset - start;
    if (!text.slice(0, start).trim()) {
      for (let prev = row - 1; prev >= 0 && prev >= row - 8 && !address.startsWith('('); prev--) {
        const above = textAt(prev);
        const prefix = above.slice(above.lastIndexOf(' ') + 1);
        if (!prefix) return;
        address = prefix + address;
        pos += prefix.length;
        if (above.trimStart() !== prefix) break;
      }
    }
  }
  if (!/^\(https?:\/\//i.test(address)) return;

  // 只接受完整的括号对，避免点击被截断的地址；网址本身可以带括号。
  let depth = 1;
  for (let i = 1; i < address.length; i++) {
    const ch = address[i];
    if (/[\s<>"\\]/.test(ch)) return;
    if (ch === '(') depth++;
    if (ch === ')' && --depth === 0) {
      if (pos > i) return;
      try {
        const url = new URL(address.slice(1, i));
        if (!url.username && !url.password) return url.href;
      } catch { return; }
      return;
    }
    if (i === address.length - 1 && y + 1 < term.rows && y < row + 8) address += textAt(++y).trimStart();
  }
}
