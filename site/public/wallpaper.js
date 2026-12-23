// The hero wallpaper: light behind ribbed glass. Each view of the app has its
// own shape, and the glass turns rib by rib from one to the next. It only draws
// while something changes. Without WebGL the CSS background shows instead.
const SHADER = `
precision highp float;
uniform vec2 size, tray;
uniform vec3 app, accentA, accentB;
uniform vec4 quiet;
uniform float dpr, rib, from, to, progress;

float bump(float d, float w) { return exp(-d * d / (w * w)); }

float day(float i) {
  if (i < 1.) return .70;
  if (i < 2.) return .73;
  if (i < 3.) return 1.;
  if (i < 4.) return .88;
  if (i < 5.) return .82;
  if (i < 6.) return .78;
  return .99;
}

// What is left: the gauge from the app icon, filled to 68%.
float gauge(vec2 p) {
  vec2 d = p - app.xy;
  float turn = mod(degrees(atan(d.y, d.x)) - 135., 360.) / 270.;
  float ring = length(d) - app.z;
  float lit = smoothstep(-.02, .68, turn) * (1. - smoothstep(.67, .70, turn));
  float rest = .24 * smoothstep(0., .12, turn) * (1. - smoothstep(.92, 1.04, turn));
  return max(lit, rest) * (bump(ring, app.z * .19) + .34 * bump(ring, app.z * .55));
}

// The tray: ripples from the icon.
float ripples(vec2 p) {
  float d = length(p - tray);
  float wave = pow(.5 + .5 * cos(d / 21.), 3.);
  return exp(-d / 210.) + .62 * wave * exp(-d / 420.);
}

// The week: seven columns, as tall as the ones in the chart.
float week(vec2 p) {
  float x = p.x / size.x * 7.;
  float below = p.y - size.y * (.95 - .89 * day(floor(x)));
  float column = below > 0. ? exp(-below / (size.y * .27)) : exp(below / 13.);
  float across = fract(x);
  return .95 * column * smoothstep(0., .09, across) * smoothstep(1., .91, across);
}

// Today: the busiest model on top.
float beams(vec2 p) {
  float sum = 0.;
  for (int i = 0; i < 5; i++) {
    float n = float(i);
    float inside = p.x - size.x * (.36 + .125 * n);
    float beam = inside > 0. ? exp(-inside / (size.x * .34)) : exp(inside / 26.);
    sum += beam * bump(p.y - size.y * (.07 + .215 * n), size.y * .05);
  }
  return sum;
}

// Cost by model: a share of the ring each.
float shares(vec2 p) {
  vec2 d = p - app.xy;
  float turn = mod(degrees(atan(d.y, d.x)) + 90., 360.) / 360.;
  float ring = length(d) - app.z * 1.12;
  float a = 0., b = .32, lit = 1.;
  if (turn > .32) { a = .32; b = .62; lit = .82; }
  if (turn > .62) { a = .62; b = .77; lit = .66; }
  if (turn > .77) { a = .77; b = .88; lit = .52; }
  if (turn > .88) { a = .88; b = 1.; lit = .40; }
  float gap = smoothstep(0., .012, turn - a) * smoothstep(0., .012, b - turn);
  return lit * gap * (bump(ring, app.z * .23) + .25 * bump(ring, app.z * .6));
}

float shape(vec2 p, float view) {
  if (view < -.5) return 0.;
  if (view < .5) return gauge(p);
  if (view < 1.5) return ripples(p);
  if (view < 2.5) return week(p);
  if (view < 3.5) return beams(p);
  return shares(p);
}

void main() {
  vec2 p = vec2(gl_FragCoord.x, size.y * dpr - gl_FragCoord.y) / dpr;
  float cell = floor(p.x / rib);
  float across = fract(p.x / rib);

  float reach = abs((cell + .5) * rib - app.x) / size.x;
  float turn = smoothstep(0., 1., progress * 1.75 - reach * .95);
  float bend = 2.1 + 3.4 * sin(turn * 3.14159);
  vec2 q = vec2((cell + .5 + (across - .5) * bend) * rib, p.y);

  float light = mix(shape(q, from), shape(q, to), turn);
  vec3 accent = mix(accentA, accentB, turn);

  // Keep the light away from the words.
  vec2 off = max(max(quiet.xy - p, p - quiet.zw), 0.);
  light = mix(min(light, 1.) * .2, light, smoothstep(24., 200., length(off)));

  vec2 uv = q / size;
  float base = .10 + .30 * smoothstep(1.25, .1, distance(uv, vec2(.62, .18)));
  float glass = (across - .5) * (.055 + .16 * light) + .05 * smoothstep(.93, 1., across);
  float h = base + light + glass;

  vec3 color = mix(vec3(.055, .067, .30), vec3(.135, .215, .80), smoothstep(.02, .42, h));
  color = mix(color, vec3(.45, .47, .98), smoothstep(.40, .74, h));
  color = mix(color, accent, smoothstep(.62, 1.02, h));
  color = mix(color, vec3(1., .95, .90), .85 * smoothstep(1.02, 1.5, h));

  float grain = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(.06711056, .00583715))));
  gl_FragColor = vec4(color + (grain - .5) * .014, 1.);
}`;

const VIEWS = { left: 0, tray: 1, week: 2, today: 3, models: 4 };
const ACCENTS = [[1, .62, .50], [.86, .68, 1], [1, .80, .47], [.45, .86, .75], [.98, .60, .76]];

// layout() returns the app's centre and gauge radius, the tray icon and the
// box around the text, all in CSS pixels.
function wallpaper(canvas, layout, still) {
  const gl = canvas.getContext('webgl', { antialias: false, alpha: false, powerPreference: 'low-power' });
  if (!gl) return () => {};
  const program = gl.createProgram();
  const corners = 'attribute vec2 at; void main() { gl_Position = vec4(at, 0., 1.); }';
  [[gl.VERTEX_SHADER, corners], [gl.FRAGMENT_SHADER, SHADER]].forEach(([type, source]) => {
    const shader = gl.createShader(type);
    gl.shaderSource(shader, source);
    gl.compileShader(shader);
    gl.attachShader(program, shader);
  });
  gl.linkProgram(program);
  if (!gl.getProgramParameter(program, gl.LINK_STATUS)) return () => {};
  gl.useProgram(program);
  gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
  gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 3, -1, -1, 3]), gl.STATIC_DRAW);
  const corner = gl.getAttribLocation(program, 'at');
  gl.enableVertexAttribArray(corner);
  gl.vertexAttribPointer(corner, 2, gl.FLOAT, false, 0, 0);
  const at = (name) => gl.getUniformLocation(program, name);

  // It opens unlit, and the gauge comes on.
  let from = -1;
  let to = 0;
  let start = performance.now();
  let length = still.matches ? 0 : 1500;
  let frame = 0;

  function measure() {
    const { clientWidth: width, clientHeight: height } = canvas;
    if (!width || !height) return;
    const dpr = Math.min(devicePixelRatio || 1, 1.5);
    canvas.width = Math.round(width * dpr);
    canvas.height = Math.round(height * dpr);
    gl.viewport(0, 0, canvas.width, canvas.height);
    const { app, tray, quiet } = layout();
    gl.uniform2f(at('size'), width, height);
    gl.uniform1f(at('dpr'), canvas.height / height);
    gl.uniform1f(at('rib'), width < 700 ? 22 : Math.max(30, width / 46));
    gl.uniform3fv(at('app'), app);
    gl.uniform2fv(at('tray'), tray);
    gl.uniform4fv(at('quiet'), quiet);
    draw();
  }

  function draw() {
    cancelAnimationFrame(frame);
    const part = length ? Math.min((performance.now() - start) / length, 1) : 1;
    gl.uniform1f(at('from'), from);
    gl.uniform1f(at('to'), to);
    gl.uniform1f(at('progress'), 1 - (1 - part) ** 2);
    gl.uniform3fv(at('accentA'), ACCENTS[Math.max(from, 0)]);
    gl.uniform3fv(at('accentB'), ACCENTS[to]);
    gl.drawArrays(gl.TRIANGLES, 0, 3);
    if (part < 1) frame = requestAnimationFrame(draw);
  }

  new ResizeObserver(measure).observe(canvas);
  canvas.addEventListener('webglcontextlost', () => { canvas.hidden = true; });
  measure();
  document.fonts.ready.then(measure);
  canvas.classList.add('ready');

  return (view) => {
    if (VIEWS[view] === to) return;
    from = to;
    to = VIEWS[view];
    start = performance.now();
    length = still.matches ? 0 : 1300;
    draw();
  };
}
