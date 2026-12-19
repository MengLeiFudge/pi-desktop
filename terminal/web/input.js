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
    return { col, row, inside: event.clientX >= rect.left && event.clientX < rect.right && event.clientY >= rect.top && event.clientY < rect.bottom };
  }
  function reportMouse(event, cell, button, release = false) {
    const modifiers = (event.shiftKey ? 4 : 0) | (event.altKey ? 8 : 0) | (event.ctrlKey ? 16 : 0);
    return `\x1b[<${button | modifiers};${cell.col};${cell.row}${release ? 'm' : 'M'}`;
  }
  function consume(event) {
    event.preventDefault();
    event.stopPropagation();
  }
  const buttonMasks = [1, 4, 2, 8, 16];
  const buttonCodes = [0, 1, 2, 128, 129];
  let capturedPointer = null;
  let lastMotion = '';
  let pressedLink;
  function clearLink() {
    pressedLink = undefined;
    if (grid.style) grid.style.cursor = '';
  }
  function resetPointer() {
    const id = capturedPointer;
    capturedPointer = null;
    lastMotion = '';
    if (id !== null && screenElement.hasPointerCapture(id)) screenElement.releasePointerCapture(id);
  }
  function cancelGesture() {
    clearLink();
    if (capturedPointer !== null && piMouseActive()) host.postMessage({ op: 'mouse', inputEpoch, data: '\x1b[O', held: false });
    resetPointer();
  }
  function forwardPointer(event) {
    if (!piMouseActive() || event.pointerType !== 'mouse') return;
    consume(event);
    // 同时按多个键时，浏览器把后续的按下和松开编码在 pointermove.button 中。
    const cell = mouseCell(event);
    const changed = event.button;
    const plain = event.isTrusted && !event.ctrlKey && !event.shiftKey && !event.altKey && !event.metaKey;
    if (pressedLink && (!plain || !cell.inside || cell.col !== pressedLink.col || cell.row !== pressedLink.row || changed > 0)) clearLink();
    if (event.type === 'pointerdown' && changed === 0 && plain && cell.inside && event.buttons === 1) {
      const url = piLinkAt(term, cell.col - 1, cell.row - 1);
      if (url) pressedLink = { ...cell, url };
    }
    let data;
    if (changed >= 0) {
      if (!buttonMasks[changed]) return;
      const release = !(event.buttons & buttonMasks[changed]);
      if (!release && capturedPointer === null) {
        term.focus();
        screenElement.setPointerCapture(event.pointerId);
        capturedPointer = event.pointerId;
      }
      if (event.pointerId !== capturedPointer) return;
      data = reportMouse(event, cell, buttonCodes[changed], release);
      lastMotion = '';
    } else {
      if (event.buttons && event.pointerId !== capturedPointer) return;
      const held = buttonMasks.findIndex(bit => event.buttons & bit);
      data = reportMouse(event, cell, 32 | (buttonCodes[held] ?? 3));
      if (data === lastMotion) return;
      lastMotion = data;
      if (!event.buttons) grid.style.cursor = cell.inside && piLinkAt(term, cell.col - 1, cell.row - 1) ? 'pointer' : '';
    }
    host.postMessage({ op: 'mouse', inputEpoch, data, held: !!event.buttons });
    if (!event.buttons && capturedPointer !== null) {
      if (changed === 0 && pressedLink && pressedLink.url === piLinkAt(term, cell.col - 1, cell.row - 1)) {
        host.postMessage({ op: 'openLink', inputEpoch, generation, url: pressedLink.url });
      }
      pressedLink = undefined;
      resetPointer();
    }
  }
  for (const type of ['pointerdown', 'pointermove', 'pointerup']) screenElement.addEventListener(type, forwardPointer, true);
  for (const type of ['pointercancel', 'lostpointercapture']) {
    screenElement.addEventListener(type, event => { if (event.pointerId === capturedPointer) cancelGesture(); });
  }
  screenElement.addEventListener('pointerleave', () => { lastMotion = ''; clearLink(); });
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
    clearLink();
    lastMotion = '';
    let dx, dy;
    [dx, wheelX] = wheelSteps(event.deltaX, wheelX, event.deltaMode);
    [dy, wheelY] = wheelSteps(event.deltaY, wheelY, event.deltaMode);
    if (!dx && !dy) return;
    const cell = mouseCell(event);
    if (dy) term.input(reportMouse(event, cell, dy < 0 ? 64 : 65).repeat(Math.abs(dy)));
    if (dx) term.input(reportMouse(event, cell, dx < 0 ? 66 : 67).repeat(Math.abs(dx)));
  }, { capture: true, passive: false });
  return selection => {
    clearLink();
    if (inputEpoch === selection.inputEpoch) return;
    resetPointer();
    inputEpoch = selection.inputEpoch;
    piSession = selection.piSession;
    wheelX = wheelY = 0;
  };
}
