// The screenshots are real. To animate a bar, a patch in the background colour
// covers it and then pulls away. Positions are in screenshot pixels.
const still = matchMedia('(prefers-reduced-motion: reduce)');
const TRACK = { widget: '#343849', today: '#292c39', card: '#1b1d26' };

function patch(picture, x, y, w, h, color, to, delay, duration) {
  const el = document.createElement('span');
  el.className = 'patch';
  el.style.cssText = `--x:${x};--y:${y};--pw:${w};--ph:${h};background:${color}`;
  if (to === 'right') el.style.borderRadius = '99px';
  picture.append(el);
  const end = to === 'right' ? 'inset(0 0 0 100%)' : 'inset(0 0 100% 0)';
  const move = el.animate([{ clipPath: 'inset(0)' }, { clipPath: end }],
    { delay, duration, easing: 'cubic-bezier(.3, .75, .25, 1)', fill: 'both' });
  move.onfinish = () => el.remove();
  return move;
}

function clear(picture) {
  picture.querySelectorAll('.patch').forEach((el) => el.remove());
}

// The app window. A question, one of the window's own buttons or the tray icon
// can change the view, and all of them stay in step.

const stage = document.querySelector('.stage');
const [appWindow, widget, dashboard, tray, chevron] =
  ['.window', '.widget', '.history', '.tray', '.chevron'].map((name) => stage.querySelector(name));
const [expand, collapse, close] =
  ['.expand', '.collapse', '.close'].map((name) => stage.querySelector(name));
const questions = document.querySelectorAll('.asks a');
const option = (id) => dashboard.querySelector('#' + id);
const narrow = matchMedia('(max-width: 44rem)');
const stacked = matchMedia('(max-width: 60rem)');
let lastDashboard = 'week';
let lastOpen = 'left';

function drawWidget(delay) {
  [234, 284, 432, 482, 630, 680, 1002].forEach((y, i) =>
    patch(widget, 51, y - 1, 547, 9, TRACK.widget, 'right', delay + i * 70, 800));
}

function drawChart(delay) {
  if (option('d1').checked) {
    [376, 428, 480, 532, 584].forEach((y, i) =>
      patch(dashboard, 1083, y - 1, 659, 17, TRACK.today, 'right', delay + i * 60, 600));
    return;
  }
  const days = option('d30').checked ? 30 : 7;
  const base = option('by-model').checked ? 582 : 620;
  const width = 1086 / days;
  for (let i = 0; i < days; i++) {
    patch(dashboard, 794 + i * width, 376, width + 1, base - 376, TRACK.card, 'up',
      delay + i * 300 / days, 550);
  }
}

function openTray(open) {
  stage.classList.toggle('tray-open', open);
  chevron.setAttribute('aria-expanded', open);
}

// The views are the widget (left), the tray with the window closed, and three
// dashboards (week, today and models).
function show(view, delay) {
  const wide = view !== 'left' && view !== 'tray';
  stage.dataset.view = view;
  stage.classList.toggle('wide', wide);
  widget.inert = view !== 'left';
  dashboard.inert = !wide;
  if (wide) lastDashboard = view;
  if (view !== 'tray') lastOpen = view;
  openTray(view === 'tray' || (view === 'left' && !narrow.matches));
  questions.forEach((link) => {
    if (link.dataset.view === view) link.setAttribute('aria-current', 'true');
    else link.removeAttribute('aria-current');
  });
  clear(appWindow);
  if (still.matches) return;
  if (view === 'left') drawWidget(delay);
  if (wide) drawChart(delay);
}

questions.forEach((link) => {
  link.onclick = (event) => {
    if (event.ctrlKey || event.metaKey || event.shiftKey) return;
    event.preventDefault();
    const { view } = link.dataset;
    if (view === 'today') option('d1').checked = true;
    if (view === 'week' || view === 'models') {
      option('d7').checked = true;
      option(view === 'week' ? 'by-provider' : 'by-model').checked = true;
    }
    show(view, 280);
    // The app sits below the questions here, so bring it into view once it has resized.
    if (stacked.matches) setTimeout(() => stage.scrollIntoView({ block: 'nearest' }), 460);
  };
});

dashboard.addEventListener('change', () => {
  const view = option('d1').checked ? 'today' : option('by-model').checked ? 'models' : 'week';
  show(view, 0);
});

// The next button is hidden until the view starts to change.
function focusSoon(button) {
  setTimeout(() => button.focus({ preventScroll: true }), 60);
}

expand.onclick = () => {
  show(lastDashboard, 280);
  focusSoon(collapse);
};
collapse.onclick = () => {
  show('left', 280);
  focusSoon(expand);
};
close.onclick = () => {
  show('tray', 0);
  focusSoon(tray);
};

tray.onclick = () => {
  show(lastOpen, 280);
  focusSoon(lastOpen === 'left' ? expand : collapse);
};
chevron.onclick = () => openTray(!stage.classList.contains('tray-open'));

[expand, collapse, close].forEach((button) => { button.hidden = false; });
show('left', 550);

// Fetch the dashboard pictures early, so a view never opens empty.
addEventListener('load', () => {
  dashboard.querySelectorAll('img').forEach((img) => { img.loading = 'eager'; });
});

const [time, day] = stage.querySelectorAll('.clock span');
function tick() {
  const now = new Date();
  time.textContent = now.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
  day.textContent = now.toLocaleDateString('en', { weekday: 'long' });
  setTimeout(tick, 60000 - now % 60000);
}
tick();

// Checksum command

const copy = document.querySelector('.code button');
if (navigator.clipboard) {
  copy.hidden = false;
  copy.onclick = async () => {
    await navigator.clipboard.writeText(copy.previousElementSibling.textContent);
    copy.textContent = 'Copied';
    setTimeout(() => { copy.textContent = 'Copy'; }, 1500);
  };
}
