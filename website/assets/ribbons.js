// Moves light along the ribbons behind the overview's heading, as on natvlabs.com. The paths follow the artwork's own
// coordinates. Nothing moves when the system asks for reduced motion.
function lightRibbons(canvas) {
  const ctx = canvas.getContext('2d');
  if (!ctx) return;

  const reduced = matchMedia('(prefers-reduced-motion: reduce)');
  let visible = false;
  let frame = 0;
  let last = 0;

  function draw(now) {
    frame = requestAnimationFrame(draw);
    if (!ctx || now - last < 1000 / 30) return;
    last = now;
    const t = now / 1000;
    ctx.clearRect(0, 0, canvas.width, canvas.height);

    const light = ctx.createLinearGradient(600, 0, 1983, 0);
    light.addColorStop(0, 'transparent');
    light.addColorStop(.38, '#4dcaff');
    light.addColorStop(.61, '#a4ddff');
    light.addColorStop(.86, '#e1a2ff');
    light.addColorStop(1, '#b195ff');
    ctx.strokeStyle = light;
    for (let i = 0; i < 40; i++) {
      const u = i / 39;
      const lift = Math.sin(t * .58 + u * 2.8) * 59;
      const sweep = Math.cos(t * .43 + u * 2) * 82;
      const crest = 105 + u * 83 + lift;
      ctx.beginPath();
      ctx.moveTo(540, 820 - u * 75);
      ctx.bezierCurveTo(1100 + sweep, 735, 1120 + sweep, crest, 1480, crest);
      ctx.bezierCurveTo(1700, crest, 1650 - sweep, 470 - u * 270, 2020, 90 + lift);
      ctx.moveTo(580, 570 + lift);
      ctx.bezierCurveTo(940, 380 + sweep, 1250, 910 - u * 125, 1470, 520 + lift);
      ctx.bezierCurveTo(1630, 270 + lift, 1750, 640 - u * 260, 2020, 300 + sweep);
      ctx.lineWidth = i % 8 === 0 ? 2 : .85;
      ctx.globalAlpha = (.08 + .13 * Math.sin(Math.PI * u)) * (.75 + .25 * Math.cos(t - u * 8));
      ctx.stroke();
    }
  }

  function update() {
    cancelAnimationFrame(frame);
    if (reduced.matches) ctx?.clearRect(0, 0, canvas.width, canvas.height);
    else if (visible) frame = requestAnimationFrame(draw);
  }
  reduced.addEventListener('change', update);
  new IntersectionObserver(([entry]) => {
    visible = entry.isIntersecting;
    update();
  }).observe(canvas);
}
lightRibbons(document.querySelector('.scene canvas'));
