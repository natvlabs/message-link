// Closes an open menu in the header or the Message Link bar on a click elsewhere or Escape. Both open and close without this.
const menus = document.querySelectorAll('.masthead details, .bar details');
document.addEventListener('click', event => {
  for (const menu of menus) if (!menu.querySelector('summary').contains(event.target)) menu.open = false;
});
document.addEventListener('keydown', event => {
  if (event.key !== 'Escape') return;
  for (const menu of menus) {
    if (!menu.open) continue;
    menu.open = false;
    menu.querySelector('summary').focus();
  }
});
