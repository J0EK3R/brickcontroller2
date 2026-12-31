// Theme (dark / light / system) and clipboard helpers of the web UI.
//
// The head script of App.razor applies the stored choice before the first paint (no flash); this file offers the
// functions the Blazor components call afterwards. The choice is stored in localStorage of the browser.
window.bc2 = {
  getTheme: function () {
    try { return localStorage.getItem('bc2-theme') || 'system'; } catch (e) { return 'system'; }
  },
  setTheme: function (theme) {
    try {
      if (theme === 'dark' || theme === 'light') {
        localStorage.setItem('bc2-theme', theme);
        document.documentElement.setAttribute('data-theme', theme);
      } else {
        localStorage.removeItem('bc2-theme');
        document.documentElement.removeAttribute('data-theme');
      }
    } catch (e) { /* storage blocked: the choice only lasts for this page */ }
  },
  // Clipboard that also works over plain HTTP from another PC, where navigator.clipboard does not exist.
  copy: async function (text) {
    try {
      if (window.isSecureContext && navigator.clipboard) {
        await navigator.clipboard.writeText(text);
        return true;
      }
    } catch (e) { /* denied: try the fallback */ }
    try {
      var area = document.createElement('textarea');
      area.value = text;
      area.setAttribute('readonly', '');
      area.style.cssText = 'position:fixed;left:-9999px;top:0;opacity:0';
      document.body.appendChild(area);
      area.select();
      area.setSelectionRange(0, text.length);
      var ok = document.execCommand('copy');
      document.body.removeChild(area);
      return ok;
    } catch (e) { return false; }
  },
  // Offers a text as a file download (export of creations, profiles and sequences).
  download: function (fileName, text) {
    var blob = new Blob([text], { type: 'application/json' });
    var url = URL.createObjectURL(blob);
    var a = document.createElement('a');
    a.href = url;
    a.download = fileName;
    document.body.appendChild(a);
    a.click();
    document.body.removeChild(a);
    setTimeout(function () { URL.revokeObjectURL(url); }, 1000);
  },
  // Reads the first file of a file input as text (import of exported creations); null when nothing is chosen.
  readFile: function (id) {
    var input = document.getElementById(id);
    var file = input && input.files && input.files[0];
    if (!file) { return Promise.resolve(null); }
    return new Promise(function (resolve, reject) {
      var reader = new FileReader();
      reader.onload = function () { resolve(reader.result); };
      reader.onerror = function () { reject(reader.error); };
      reader.readAsText(file);
    });
  },
  // Name and size of the first file of a file input; null when nothing is chosen.
  fileInfo: function (id) {
    var input = document.getElementById(id);
    var file = input && input.files && input.files[0];
    return file ? { name: file.name, size: file.size } : null;
  },
  // Reads one slice of the first file of a file input as base64 (binary files are fetched in pieces so no single message is large).
  readFileChunk: function (id, offset, length) {
    var input = document.getElementById(id);
    var file = input && input.files && input.files[0];
    if (!file) { return Promise.resolve(null); }
    return new Promise(function (resolve, reject) {
      var reader = new FileReader();
      reader.onload = function () { resolve(String(reader.result).substring(String(reader.result).indexOf(',') + 1)); };
      reader.onerror = function () { reject(reader.error); };
      reader.readAsDataURL(file.slice(offset, offset + length));
    });
  },
  // Full screen toggle of the play page.
  fullscreen: function () {
    if (document.fullscreenElement) { document.exitFullscreen(); }
    else if (document.documentElement.requestFullscreen) { document.documentElement.requestFullscreen(); }
  },
  // Focuses the first input of the open dialog (called after the dialog was rendered).
  focusDialog: function () {
    var el = document.querySelector('.modal input, .modal button.primary');
    if (el) { el.focus(); if (el.select) { el.select(); } }
  }
};
