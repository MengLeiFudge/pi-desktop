function bindTerminalInput(term, host, screenElement, zoom) {
  let inputEpoch = -1;
  let piSession = false;
  let wheelX = 0;
  let wheelY = 0;
  term.onData(data => {
    if (inputEpoch >= 0 && !/^\x1b(?:\]|P)/.test(data)) host.postMessage({ op: 'input', inputEpoch, data });
  });
  term.attachCustomKeyEventHandler(event => {
    if (event.type !== 'keydown') return true;
    const key = event.key.toLowerCase();
    const piPaste = key === 'v' && piSession && event.altKey && !event.ctrlKey;
    if (!piPaste && (!event.ctrlKey || event.altKey)) return true;
    if (key === ',' && !event.shiftKey && !event.metaKey && !event.isComposing) {
      if (!event.repeat) host.postMessage({ op: 'settings' });
    } else if (key === 'v') {
      host.postMessage({ op: 'paste', inputEpoch });
    } else if (key === 'c' && term.hasSelection()) {
      host.postMessage({ op: 'copy', data: term.getSelection() });
      term.clearSelection();
    } else if (['0', '=', '+', '-'].includes(key)) {
      zoom(key === '0' ? 12 : points + (key === '-' ? -1 : 1));
    } else return true;
    event.preventDefault();
    return false;
  });
  const grid = screenElement.querySelector('.xterm-screen');
  // ConPTY 可能吃掉模式切换指令。全屏 Pi 直接接收 SGR，普通终端继续由 xterm 处理。
  function piMouseActive() {
    return piSession && term.buffer.active.type === 'alternate';
  }
  function mouseCell(event) {
    const rect = grid.getBoundingClientRect();
    const col = Math.min(term.cols, Math.max(1, 1 + Math.floor((event.clientX - rect.left) * term.cols / rect.width)));
    const row = Math.min(term.rows, Math.max(1, 1 + Math.floor((event.clientY - rect.top) * term.rows / rect.height)));
    return `${col};${row}`;
  }
  function reportMouse(event, button, release = false, cell = mouseCell(event)) {
    const modifiers = (event.shiftKey ? 4 : 0) | (event.altKey ? 8 : 0) | (event.ctrlKey ? 16 : 0);
    return `\x1b[<${button | modifiers};${cell}${release ? 'm' : 'M'}`;
  }
  function consume(event) {
    event.preventDefault();
    event.stopPropagation();
  }
  const buttonMasks = [1, 4, 2, 8, 16];
  const buttonCodes = [0, 1, 2, 128, 129];
  const dragThresholdPx = 4;
  let pendingClick = null;
  let capturedPointer = null;
  let lastMotion = '';
  function resetPointer() {
    const id = capturedPointer;
    capturedPointer = null;
    pendingClick = null;
    lastMotion = '';
    if (id !== null && screenElement.hasPointerCapture(id)) screenElement.releasePointerCapture(id);
  }
  function cancelGesture() {
    if (capturedPointer !== null && piMouseActive()) host.postMessage({ op: 'mouse', inputEpoch, data: '\x1b[O', held: false });
    resetPointer();
  }
  function forwardPointer(event) {
    if (!piMouseActive() || event.pointerType !== 'mouse') return;
    consume(event);
    // 同时按多个键时，浏览器把后续的按下和松开编码在 pointermove.button 中。
    const changed = event.button;
    let cell = mouseCell(event);
    // Pi 收到一次按住左键的移动就会取消点击。跨格且位移足够时才开始拖选。
    if (pendingClick && event.pointerId === capturedPointer) {
      const { x, y, cell: startCell } = pendingClick;
      if (cell === startCell || Math.hypot(event.clientX - x, event.clientY - y) < dragThresholdPx) {
        if (changed < 0 && event.buttons === 1) return;
        if (changed === 0 && !event.buttons) cell = startCell;
      }
      pendingClick = null;
    }
    let data;
    if (changed >= 0) {
      if (!buttonMasks[changed]) return;
      const release = !(event.buttons & buttonMasks[changed]);
      if (!release && capturedPointer === null) {
        term.focus();
        screenElement.setPointerCapture(event.pointerId);
        capturedPointer = event.pointerId;
        if (changed === 0 && event.buttons === 1) pendingClick = { x: event.clientX, y: event.clientY, cell };
      }
      if (event.pointerId !== capturedPointer) return;
      data = reportMouse(event, buttonCodes[changed], release, cell);
      lastMotion = '';
    } else {
      if (event.buttons && event.pointerId !== capturedPointer) return;
      const held = buttonMasks.findIndex(bit => event.buttons & bit);
      data = reportMouse(event, 32 | (buttonCodes[held] ?? 3), false, cell);
      if (data === lastMotion) return;
      lastMotion = data;
    }
    host.postMessage({ op: 'mouse', inputEpoch, data, held: !!event.buttons });
    if (!event.buttons && capturedPointer !== null) resetPointer();
  }
  for (const type of ['pointerdown', 'pointermove', 'pointerup']) screenElement.addEventListener(type, forwardPointer, true);
  for (const type of ['pointercancel', 'lostpointercapture']) {
    screenElement.addEventListener(type, event => { if (event.pointerId === capturedPointer) cancelGesture(); });
  }
  screenElement.addEventListener('pointerleave', () => { lastMotion = ''; });
  window.addEventListener('blur', cancelGesture);
  for (const type of ['contextmenu', 'auxclick', 'mousedown', 'mouseup', 'mousemove']) {
    screenElement.addEventListener(type, event => { if (piMouseActive()) consume(event); }, true);
  }
  function wheelSteps(delta, previous, mode) {
    // 整格滚轮常见步长为 100 或 120，触控板的小增量按同一方向累积。
    if (mode !== WheelEvent.DOM_DELTA_PIXEL) return [Math.sign(delta), 0];
    if (delta && delta % 120 === 0) return [delta / 120, 0];
    if (delta * previous < 0) previous = 0;
    const total = previous + delta / 100;
    return [Math.trunc(total), total % 1];
  }
  window.addEventListener('wheel', event => {
    if (!piMouseActive()) {
      if (event.ctrlKey && event.deltaY) {
        consume(event);
        zoom(points - Math.sign(event.deltaY));
      }
      return;
    }
    consume(event);
    let dx, dy;
    [dx, wheelX] = wheelSteps(event.deltaX, wheelX, event.deltaMode);
    [dy, wheelY] = wheelSteps(event.deltaY, wheelY, event.deltaMode);
    if (dy) term.input(reportMouse(event, dy < 0 ? 64 : 65).repeat(Math.abs(dy)));
    if (dx) term.input(reportMouse(event, dx < 0 ? 66 : 67).repeat(Math.abs(dx)));
  }, { capture: true, passive: false });
  return selection => {
    if (inputEpoch === selection.inputEpoch) return;
    resetPointer();
    inputEpoch = selection.inputEpoch;
    piSession = selection.piSession;
    wheelX = wheelY = 0;
  };
}
