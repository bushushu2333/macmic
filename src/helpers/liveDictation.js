// macmic modifications Copyright 2026 bushushu2333. See NOTICE and LICENSE.
class LiveDictation {
  constructor(nativeInput, id) {
    this.nativeInput = nativeInput;
    this.id = id;
    this.inserted = '';
    this.requested = '';
    this.finished = false;
    this.interrupted = false;
    this.controller = new AbortController();
    this.queue = this.nativeInput.liveInput('open', id).then(opened => {
      if (opened !== 1) this.interrupted = true;
    });
  }

  append(text) {
    if (this.finished || text === this.requested || !text.startsWith(this.requested)) return;
    this.requested = text;
    this.queue = this.queue.then(async () => {
      if (this.finished || this.interrupted) return;
      const rest = text.slice(this.inserted.length);
      for (let offset = 0; offset < rest.length && !this.finished;) {
        let end = Math.min(offset + 384, rest.length);
        if (end < rest.length && /[\uD800-\uDBFF]/.test(rest[end - 1])) end--;
        const part = rest.slice(offset, end);
        const count = await this.nativeInput.liveInput('write', this.id, part, this.controller.signal);
        this.inserted += part.slice(0, count);
        if (count !== part.length) {
          this.interrupted = true;
          break;
        }
        offset = end;
      }
    });
  }

  async finish(text) {
    this.append(text);
    await this.queue;
    this.cancel();
    return { complete: this.inserted === text };
  }

  cancel() {
    if (this.finished) return;
    this.finished = true;
    this.controller.abort();
    void this.nativeInput.liveInput('close', this.id);
  }
}

module.exports = LiveDictation;
