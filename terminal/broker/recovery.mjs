// 只保存在内存中。检查点之前的输出要等解析线程确认序列化成功后才能释放。
export class ScreenRecovery {
  constructor(cols, rows) {
    this.base = { cols, rows, data: '' };
    this.tail = [];
    this.size = 0;
    this.pending = null;
    this.attempt = 1;
  }

  record(operation) {
    this.tail.push(operation);
    this.size += operation.data?.length ?? 0;
    if (this.pending || (this.size < 512 * 1024 * this.attempt && this.tail.length < 2048 * this.attempt)) return false;
    this.pending = { count: this.tail.length, size: this.size };
    return true;
  }

  commit({ cols = this.base.cols, rows = this.base.rows, data = '', failed }) {
    if (!this.pending) return;
    // 序列化连续失败时限制回放日志大小。仅影响解析线程随后崩溃时可恢复的历史。
    if (failed && this.attempt < 4) {
      this.attempt++;
      this.pending = null;
      return;
    }
    this.attempt = 1;
    this.base = { cols, rows, data };
    this.tail.splice(0, this.pending.count);
    this.size -= this.pending.size;
    this.pending = null;
  }

  replay(tag, send) {
    this.pending = null;
    send({ type: 'create', tag, cols: this.base.cols, rows: this.base.rows, replay: true });
    if (this.base.data) send({ type: 'data', tag, data: this.base.data });
    for (const operation of this.tail) send(operation);
    send({ type: 'live', tag });
    return this.base.data.length + this.size;
  }
}
