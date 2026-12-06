const { app } = require('electron');
const { spawn } = require('node:child_process');
const path = require('node:path');
const readline = require('node:readline');

class NativeShortcut {
  constructor(onTrigger, logger = null) {
    this.onTrigger = onTrigger;
    this.logger = logger;
    this.child = null;
    this.timer = null;
    this.ready = false;
    this.lastStatus = 0;
    this.stopped = true;
    this.watchdog = null;
    this.inputAvailable = false;
    this.inputRequests = new Map();
    this.requestNumber = 0;
  }
  isReady() { return this.ready && Date.now() - this.lastStatus < 15000; }
  supportsLiveInput() { return this.isReady() && this.inputAvailable; }
  liveInput(command, id) {
    if (!this.supportsLiveInput() || !this.child?.stdin?.writable) return Promise.resolve(0);
    const request = ++this.requestNumber;
    return new Promise(resolve => {
      const finish = value => {
        clearTimeout(timer);
        this.inputRequests.delete(request);
        resolve(command === 'target' ? (/^\d+:\d+$/.test(value) ? value : null) : value === 1 ? 1 : 0);
      };
      const timer = setTimeout(() => finish(0), 1800);
      this.inputRequests.set(request, finish);
      this.child.stdin.write(`${request} ${command} ${id}\n`, error => { if (error) finish(0); });
    });
  }
  closeInputRequests() {
    this.inputAvailable = false;
    for (const finish of this.inputRequests.values()) finish(0);
  }
  start() {
    if (!['darwin', 'win32'].includes(process.platform) || this.child) return;
    this.stopped = false;
    clearTimeout(this.timer);
    const filename = process.platform === 'win32' ? 'macmic-hotkey.exe' : 'macmic-hotkey';
    const executable = app.isPackaged ? path.join(process.resourcesPath, 'native', filename)
      : path.join(__dirname, '..', '..', 'native', 'bin', filename);
    const args = process.platform === 'win32' ? ['--parent-pid', String(process.pid)] : [];
    const child = spawn(executable, args, { stdio: [process.platform === 'win32' ? 'pipe' : 'ignore', 'pipe', 'ignore'], windowsHide: true });
    child.stdin?.on('error', () => { if (this.child === child) this.closeInputRequests(); });
    this.child = child;
    this.lastStatus = Date.now();
    this.watchdog = setInterval(() => {
      if (this.child === child && Date.now() - this.lastStatus > 20000) this.restart();
    }, 10000);
    const lines = readline.createInterface({ input: child.stdout });
    lines.on('line', line => {
      if (this.child !== child) return;
      try {
        const value = JSON.parse(line);
        if (value.type === 'status') {
          const ready = value.ready === true;
          if (this.ready !== ready) this.logger?.info('原生快捷键连接状态', { ready, liveInput: value.liveInput === true });
          this.ready = ready; this.lastStatus = Date.now();
          this.inputAvailable = ready && value.liveInput === true;
        }
        if (value.type === 'trigger' && this.isReady()) this.onTrigger();
        if (value.type === 'input') this.inputRequests.get(value.request)?.(value.target ?? value.count);
      } catch { /* Ignore invalid native replies. */ }
    });
    const ended = () => {
      lines.close();
      if (this.child !== child) return;
      clearInterval(this.watchdog);
      this.child = null; this.ready = false;
      this.closeInputRequests();
      if (!this.stopped) this.timer = setTimeout(() => this.start(), 15000);
    };
    child.once('error', ended);
    child.once('exit', ended);
  }
  restart() { this.stop(); this.start(); }
  stop() {
    this.stopped = true; clearTimeout(this.timer); clearInterval(this.watchdog);
    const child = this.child; this.child = null; this.ready = false;
    this.closeInputRequests();
    child?.kill();
  }
}
module.exports = NativeShortcut;
