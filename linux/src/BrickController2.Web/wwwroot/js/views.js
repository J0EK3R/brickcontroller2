// Remembered list view per page (localStorage) and keyboard handling of the "View" menu.
//
// Keys are "bc2-view-<page>"; the value is the key of a view (xl, large, ... see ListViewMode.cs). Unknown values are
// ignored by the C# side.
window.bc2.getView = function (page) {
  try { return localStorage.getItem('bc2-view-' + page); } catch (e) { return null; }
};
window.bc2.setView = function (page, key) {
  try { localStorage.setItem('bc2-view-' + page, key); } catch (e) { /* storage blocked: the choice lasts for this page only */ }
};
// Focuses the checked entry of an open menu (called right after it opened).
window.bc2.focusMenu = function (menu) {
  if (!menu) { return; }
  var item = menu.querySelector('[aria-checked="true"]') || menu.querySelector('[role^="menuitem"]');
  if (item) { item.focus(); }
};
// Arrow keys, Home, End move through the entries of an open menu; Escape closes it and returns to the button.
document.addEventListener('keydown', function (e) {
  var menu = e.target && e.target.closest ? e.target.closest('.vm-menu') : null;
  if (!menu) { return; }
  var items = Array.prototype.slice.call(menu.querySelectorAll('[role^="menuitem"]'));
  var index = items.indexOf(document.activeElement);
  if (e.key === 'ArrowDown') { items[(index + 1) % items.length].focus(); e.preventDefault(); }
  else if (e.key === 'ArrowUp') { items[(index - 1 + items.length) % items.length].focus(); e.preventDefault(); }
  else if (e.key === 'Home') { items[0].focus(); e.preventDefault(); }
  else if (e.key === 'End') { items[items.length - 1].focus(); e.preventDefault(); }
  else if (e.key === 'Escape') {
    var host = menu.closest('.vm');
    var backdrop = host && host.querySelector('.vm-backdrop');
    var button = host && host.querySelector('.vm-btn');
    if (backdrop) { backdrop.click(); }
    // the menu is removed by the re-render; give the focus back to the button that opened it
    if (button) { setTimeout(function () { button.focus(); }, 50); }
    e.preventDefault();
  }
});
