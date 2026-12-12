// Closes the header's Apps menu on a click elsewhere or Escape. The menu opens and closes without this.
const menu = document.querySelector('.masthead details');
document.addEventListener('click', event => {
  if (!event.target.closest('.masthead summary')) menu.open = false;
});
document.addEventListener('keydown', event => {
  if (event.key !== 'Escape' || !menu.open) return;
  menu.open = false;
  menu.querySelector('summary').focus();
});
