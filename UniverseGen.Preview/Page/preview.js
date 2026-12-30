const $ = id => document.getElementById(id);
const form = $('settings'), galaxy = $('galaxy'), globe = $('globe'), found = $('found');
const number = (n, digits = 0) => n.toLocaleString('en-GB', { maximumFractionDigits: digits });

const starKinds = {
  O: ['Blue star', '#9db8ff'], B: ['Blue-white star', '#b9ccff'], A: ['White star', '#e4ebff'], F: ['Yellow-white star', '#fff6dc'], G: ['Yellow star', '#ffe28a'],
  K: ['Orange star', '#ffb45c'], M: ['Red star', '#ff7a4a'], WhiteDwarf: ['White dwarf', '#dfeaff'], NeutronStar: ['Neutron star', '#a8f0ff'], BlackHole: ['Black hole', '#000'],
};
const worldKinds = {
  Terrestrial: ['Rocky planet', '#6f8f47'], OceanWorld: ['Ocean planet', '#2f75ad'], Desert: ['Desert planet', '#d6b072'], Lava: ['Lava planet', '#ff7a22'], Frozen: ['Frozen planet', '#cfe2ee'],
  Airless: ['Airless planet', '#938a7f'], GasGiant: ['Gas giant', '#c79a6b'], IceGiant: ['Ice giant', '#7fb0de'], AsteroidBelt: ['Asteroid belt', '#8a8178'],
};
const moonKinds = { Small: ['Small moon', '#8a8178'], Rocky: ['Rocky moon', '#a3917d'], Icy: ['Icy moon', '#cfe2ee'], Large: ['Large moon', '#c4c1bb'] };

/** Makes an element: attributes by name, listeners as onclick, and then what's in it. */
function make(tag, attributes = {}, ...inside) {
  const made = document.createElement(tag);
  for (const [name, value] of Object.entries(attributes)) name in made ? made[name] = value : made.setAttribute(name, value);
  made.append(...inside);
  return made;
}

async function ask(path, more = {}, signal) {
  const answer = await fetch(`/${path}?${new URLSearchParams({ ...settings(), ...more })}`, { signal });
  if (!answer.ok) throw new Error(await answer.text() || 'The preview couldn’t make that.');
  return answer;
}
function complain(error) {
  if (error.name === 'AbortError') return;
  const lost = error instanceof TypeError;   // what fetch throws when nothing answers
  show('That didn’t work', make('p', { className: 'problem' }, lost ? 'The preview has stopped. Start it again, then reload this page.' : error.message));
}
function show(title, ...inside) { found.replaceChildren(make('h2', {}, title), ...inside); }

// ── the galaxy ──────────────────────────────────────────────────────────────

function settings() {
  const all = {};
  for (const field of form.elements) if (field.name) all[field.name] = 'percent' in field.dataset ? field.value / 100 : field.value;
  return all;
}

let drawing = new AbortController(), about = '';
async function draw() {
  for (const label of form.querySelectorAll('label')) {
    label.hidden = 'for' in label.dataset && !label.dataset.for.split(' ').includes(form.type.value);
    const field = label.querySelector('input[type=range]');
    if (field) label.querySelector('output').value = field.value + ('percent' in field.dataset ? '%' : '');
  }
  if (!form.reportValidity()) return;
  writeCode();
  drawing.abort();
  const { signal } = drawing = new AbortController();
  try {
    const [picture, count] = [ask('galaxy', {}, signal), ask('about', {}, signal)];
    count.catch(() => {});   // the picture says it, if they've both failed
    const pixels = await (await picture).arrayBuffer();
    galaxy.getContext('2d').putImageData(new ImageData(new Uint8ClampedArray(pixels), galaxy.width), 0, 0);
    toGalaxy();
    $('mark').hidden = true;
    show('What’s there', make('p', {}, 'Click anywhere in the galaxy to see its stars.'));
    const facts = await (await count).json();
    $('caption').textContent = about = `About ${number(Number(facts.stars.toPrecision(2)))} stars, ${number(facts.across)} light years across`;
  } catch (error) { complain(error); }
}

/** The C# that makes this galaxy, with only what isn't as it comes. */
function writeCode() {
  const s = settings(), usual = { type: 'Spiral', age: 'Mature', arms: '4', armTightness: .5, armWidth: .25, bulgeFactor: .2, dissipation: .15, barStrength: 0 }, lines = [];
  for (const [name, value] of Object.entries(s)) {
    if (value === usual[name]) continue;
    const written = name === 'type' ? `GalaxyType.${value}` : name === 'age' ? `GalaxyAge.${value}` : typeof value === 'number' ? `${value}f` : value;
    lines.push(`    ${name[0].toUpperCase()}${name.slice(1)} = ${written},`);
  }
  $('code').textContent = `var galaxy = new GalaxyParams\n{\n${lines.join('\n')}\n};\nvar map = new GalaxyGenerator()\n    .Generate(galaxy, 512);`;
}

let waiting;
form.addEventListener('input', () => { clearTimeout(waiting); waiting = setTimeout(draw, 60); });
form.addEventListener('submit', e => e.preventDefault());
$('another').addEventListener('click', () => { form.seed.value = Math.floor(Math.random() * 1e9); draw(); });
$('copy').addEventListener('click', async () => {
  await navigator.clipboard.writeText($('code').textContent);
  $('copy').textContent = 'Copied';
  setTimeout(() => $('copy').textContent = 'Copy', 1500);
});

function toGalaxy() {
  turning = false;
  [galaxy.hidden, globe.hidden, $('back').hidden] = [false, true, true];
  $('mark').hidden = !$('mark').style.left;
  $('caption').textContent = about;
}
$('back').addEventListener('click', toGalaxy);

galaxy.addEventListener('click', e => {
  const box = galaxy.getBoundingClientRect();
  look((e.clientX - box.left) / box.width, (e.clientY - box.top) / box.height);
});
// With the keyboard, Enter looks at somewhere in the arms.
galaxy.addEventListener('keydown', e => { if (e.key === 'Enter') look(.5 + (Math.random() - .5) * .7, .5 + (Math.random() - .5) * .7); });

async function look(x, y) {
  Object.assign($('mark').style, { left: `${100 * x}%`, top: `${100 * y}%` });
  $('mark').hidden = false;
  try {
    const here = await (await ask('stars', { x: 2 * x - 1, z: 2 * y - 1 })).json();
    if (!here.count) return show('Empty space', make('p', {}, 'There are no stars near here. Try closer to the middle.'));
    const back = () => show('Stars here',
      make('p', { className: 'soft' }, `${here.count > here.stars.length ? `The ${here.stars.length} brightest of ${here.count}` : `All ${here.count}`} in a piece ${number(here.across)} light years across`),
      make('ul', {}, ...here.stars.map(star => row(starWords(star), () => open(star, back)))));
    back();
  } catch (error) { complain(error); }
}

function starWords(star) {
  let [kind, colour] = starKinds[star.class];
  if (star.isSupergiant || star.isGiant) kind = kind.replace('star', star.isSupergiant ? 'supergiant' : 'giant');
  const suns = star.suns === 0 ? '' : star.suns < .001 ? ', very faint' : `, ${number(star.suns, star.suns < 1 ? 3 : star.suns < 10 ? 1 : 0)} × the Sun’s light`;
  return [star.name, `${kind}${suns}${star.isBinary ? ', with a companion' : ''}`, colour];
}

function row([name, words, colour], onclick, disabled = false) {
  const dot = make('i');
  dot.style.background = colour;
  return make('li', {}, make('button', { type: 'button', onclick, disabled }, dot, name, make('small', {}, words)));
}

// ── a star's planets ────────────────────────────────────────────────────────

async function open(star, back) {
  try {
    const worlds = await (await ask('system', { star: star.id })).json();
    const list = make('ul', {}, ...worlds.map((world, body) => {
      const item = row(worldWords(world), e => visit(e, world.name, worldWords(world)[1], { star: star.id, body }), !world.round);
      if (world.moons.length) item.append(make('ul', {}, ...world.moons.map((m, moon) =>
        row([m.name, `${moonKinds[m.type][0]}, ${number(m.radiusKm)} km in radius`, moonKinds[m.type][1]],
          e => visit(e, m.name, moonKinds[m.type][0], { star: star.id, body, moon }), !m.round))));
      return item;
    }));
    show(star.name, make('p', { className: 'soft' }, starWords(star)[1]), make('button', { type: 'button', onclick: back }, 'Back to the stars'),
      worlds.length ? list : make('p', {}, 'It has no planets.'));
  } catch (error) { complain(error); }
}

function worldWords(world) {
  const [kind, colour] = worldKinds[world.type];
  return [world.name, world.type === 'AsteroidBelt' ? `${kind}, ${number(world.orbitAu, 1)} AU out`
    : `${kind}, ${number(world.radiusKm)} km in radius, ${number(world.temperatureC)} °C${world.isHabitable ? ', habitable' : ''}`, colour];
}

async function visit(e, name, words, place) {
  const button = e.currentTarget;
  try {
    const pixels = await (await ask('globe', place)).arrayBuffer();
    for (const other of found.querySelectorAll('[aria-current]')) other.removeAttribute('aria-current');
    button.setAttribute('aria-current', 'true');
    faces = new Uint32Array(pixels);
    side = Math.sqrt(faces.length / 6);
    [galaxy.hidden, globe.hidden, $('back').hidden, $('mark').hidden] = [true, false, false, true];
    $('caption').textContent = `${name}. ${words}. Drag it to turn it.`;
    globe.setAttribute('aria-label', `${name}, which the arrow keys turn`);
    [turn, tilt] = [0, .3];
    if (!turning) { turning = !matchMedia('(prefers-reduced-motion: reduce)').matches; last = 0; if (turning) requestAnimationFrame(spin); }
    paintGlobe();
  } catch (error) { complain(error); }
}

// ── the globe ───────────────────────────────────────────────────────────────

let faces, side, turn = 0, tilt = 0, turning = false, last = 0;
const pen = globe.getContext('2d'), image = pen.createImageData(globe.width, globe.height), out = new Uint32Array(image.data.buffer);

/** Goes from each point on the screen to the place on the globe that's there, and looks up its colour. */
function paintGlobe() {
  const size = globe.width, radius = size * .46, [ct, st, cp, sp] = [Math.cos(turn), Math.sin(turn), Math.cos(tilt), Math.sin(tilt)];
  for (let row = 0, i = 0; row < size; row++) {
    const y = (size / 2 - row - .5) / radius;
    for (let column = 0; column < size; column++, i++) {
      const x = (column + .5 - size / 2) / radius, off = 1 - x * x - y * y;
      if (off <= 0) { out[i] = 0xff000000; continue; }
      const z = Math.sqrt(off), py = y * cp + z * sp, z1 = z * cp - y * sp, px = x * ct + z1 * st, pz = z1 * ct - x * st;
      // The faces of the cube are laid out as PlanetSurface has them.
      const ax = Math.abs(px), ay = Math.abs(py), az = Math.abs(pz);
      let face, a, b;
      if (ax >= ay && ax >= az) [face, a, b] = px > 0 ? [0, -pz / ax, -py / ax] : [1, pz / ax, -py / ax];
      else if (ay >= az) [face, a, b] = py > 0 ? [2, px / ay, pz / ay] : [3, px / ay, -pz / ay];
      else [face, a, b] = pz > 0 ? [4, px / az, -py / az] : [5, -px / az, -py / az];
      const colour = faces[(face * side + Math.round((b + 1) / 2 * (side - 1))) * side + Math.round((a + 1) / 2 * (side - 1))];
      // Sunlight from the upper left, and a little everywhere else, so there's always something to see.
      const light = (.12 + 1.05 * Math.max(0, -.5 * x + .45 * y + .74 * z)) * Math.min(1, off * radius / 2);
      out[i] = 0xff000000 | Math.min(255, (colour >> 16 & 255) * light) << 16 | Math.min(255, (colour >> 8 & 255) * light) << 8 | Math.min(255, (colour & 255) * light);
    }
  }
  pen.putImageData(image, 0, 0);
}

function spin(now) {
  if (!turning) return;
  if (last) turn -= (now - last) / 1000 * .12;
  last = now;
  paintGlobe();
  requestAnimationFrame(spin);
}
function push(across, up) {
  turning = false;
  turn -= across;
  tilt = Math.max(-1.5, Math.min(1.5, tilt + up));
  paintGlobe();
}
globe.addEventListener('pointerdown', e => { turning = false; globe.setPointerCapture(e.pointerId); });
globe.addEventListener('pointermove', e => {
  if (!globe.hasPointerCapture(e.pointerId)) return;
  const scale = 2.2 / globe.getBoundingClientRect().width;
  push(e.movementX * scale, e.movementY * scale);
});
globe.addEventListener('keydown', e => {
  const way = { ArrowLeft: [-.1, 0], ArrowRight: [.1, 0], ArrowUp: [0, -.1], ArrowDown: [0, .1] }[e.key];
  if (way) { e.preventDefault(); push(...way); }
});

draw();
