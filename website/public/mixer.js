// The "Try the routing" model: channels on the left, the places they can go on the right, a line for each send.
// The levels are made up (no audio plays); faders and sends change them the way Leyline's do.
(() => {
  const patch = document.getElementById("patch");
  const status = document.getElementById("patch-status");
  if (!patch) return;

  const PLACES = [
    { id: "you", button: "Headphones", title: "Your headphones", verb: "You hear", color: "#3ddc97" },
    { id: "stream", button: "Stream", title: "Your stream", verb: "Viewers hear", color: "#b6a8ff" },
    { id: "call", button: "Call", title: "Your call", verb: "Friends hear", color: "#b6a8ff" },
  ];

  // rate: how quickly the level moves; low/high: the range it moves in, in dB
  const CHANNELS = [
    { name: "Microphone", tint: "#448aff", db: 0, to: ["stream", "call"], rate: 5.5, low: -42, high: -9 },
    { name: "Game", tint: "#d06a6a", db: -6, to: ["you", "stream"], rate: 3.1, low: -28, high: -5 },
    { name: "Music", tint: "#c06ad0", db: -14, to: ["you", "stream"], rate: 7.3, low: -16, high: -6 },
    { name: "Browser", tint: "#a85cc0", db: -8, to: ["you"], rate: 2.2, low: -34, high: -12 },
    { name: "Voice Chat", tint: "#fbc02d", db: 0, to: ["you", "stream"], rate: 4.4, low: -44, high: -10 },
  ];

  const MIN_DB = -60;
  const el = (tag, className, text) => {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text) node.textContent = text;
    return node;
  };
  const svg = (tag) => document.createElementNS("http://www.w3.org/2000/svg", tag);
  const dbText = (db) => (db <= MIN_DB ? "Silent" : `${db > 0 ? "+" : db < 0 ? "−" : ""}${Math.abs(db)} dB`);
  const scale = (db) => Math.min(1, Math.max(0, (db - MIN_DB) / -MIN_DB));
  const list = (names) =>
    names.length < 2 ? names.join("") : `${names.slice(0, -1).join(", ")} and ${names[names.length - 1]}`;

  const makeMeter = () => {
    const meter = el("div", "meter");
    meter.setAttribute("aria-hidden", "true");
    const fill = el("i");
    meter.append(fill);
    return { meter, fill };
  };

  const lines = svg("svg");
  lines.classList.add("lines");
  lines.setAttribute("aria-hidden", "true");

  const channelList = el("ul", "channels");
  const placeList = el("ul", "places");

  for (const place of PLACES) {
    place.card = el("li", place.id === "you" ? "place to-you" : "place");
    const { meter, fill } = makeMeter();
    place.fill = fill;
    place.text = el("p");
    place.card.append(el("h3", "", place.title), meter, place.text);
    placeList.append(place.card);
  }

  for (const channel of CHANNELS) {
    channel.sends = new Set(channel.to);
    channel.lines = new Map();
    channel.row = el("li", "channel");
    channel.row.style.setProperty("--tint", channel.tint);

    const name = el("div", "channel-name", channel.name);
    const value = el("span", "channel-db", dbText(channel.db));
    name.append(value);

    const fader = el("input");
    Object.assign(fader, { type: "range", min: MIN_DB, max: 12, step: 1, value: channel.db });
    fader.setAttribute("aria-label", `${channel.name} level`);
    fader.setAttribute("aria-valuetext", dbText(channel.db));
    fader.addEventListener("input", () => {
      const wasHeard = channel.db > MIN_DB;
      channel.db = Number(fader.value);
      if (wasHeard !== channel.db > MIN_DB) PLACES.forEach(describe);
      value.textContent = dbText(channel.db);
      fader.setAttribute("aria-valuetext", dbText(channel.db));
      if (!running) draw();
    });

    const { meter, fill } = makeMeter();
    channel.fill = fill;
    const level = el("div", "level");
    level.append(fader, meter);

    const sends = el("div", "sends");
    sends.setAttribute("role", "group");
    sends.setAttribute("aria-label", `Where ${channel.name} goes`);
    for (const place of PLACES) {
      const button = el("button", place.id === "you" ? "to-you" : "", place.button);
      button.type = "button";
      button.setAttribute("aria-pressed", String(channel.sends.has(place.id)));
      button.addEventListener("click", () => {
        const on = !channel.sends.has(place.id);
        if (on) channel.sends.add(place.id);
        else channel.sends.delete(place.id);
        button.setAttribute("aria-pressed", String(on));
        describe(place);
        status.textContent = place.text.textContent;
        draw();
      });
      sends.append(button);

      const line = svg("path");
      line.setAttribute("stroke", place.color);
      lines.append(line);
      channel.lines.set(place.id, line);
    }

    channel.row.append(name, level, sends);
    channelList.append(channel.row);
  }

  function describe(place) {
    const names = CHANNELS.filter((c) => c.sends.has(place.id) && c.db > MIN_DB).map((c) => c.name);
    let text = names.length ? `${place.verb} ${list(names)}.` : `${place.verb} nothing.`;
    if (place.id === "call" && names.includes("Voice Chat")) text += " They’d hear themselves too.";
    if (place.id === "you" && names.includes("Microphone")) text += " That includes your own voice.";
    place.text.textContent = text;
  }

  // Lines run from each channel's right edge to the place's left edge, spread out so they don't share one point
  function layout() {
    const box = patch.getBoundingClientRect();
    CHANNELS.forEach((channel, c) => {
      const row = channel.row.getBoundingClientRect();
      PLACES.forEach((place, p) => {
        const card = place.card.getBoundingClientRect();
        const x1 = row.right - box.left + 3;
        const y1 = row.top - box.top + row.height / 2 + (p - 1) * 12;
        const x2 = card.left - box.left - 4;
        const y2 = card.top - box.top + card.height / 2 + (c - (CHANNELS.length - 1) / 2) * 13;
        const bend = (x2 - x1) * 0.5;
        channel.lines.get(place.id).setAttribute("d", `M${x1} ${y1}C${x1 + bend} ${y1} ${x2 - bend} ${y2} ${x2} ${y2}`);
      });
    });
  }

  let time = 4;
  function draw() {
    const power = new Map(PLACES.map((p) => [p.id, 0]));
    CHANNELS.forEach((channel, i) => {
      const t = time * channel.rate + i * 11;
      const wave = 0.5 + 0.28 * Math.sin(t) + 0.14 * Math.sin(t * 2.7 + i) + 0.08 * Math.sin(t * 6.1);
      const source = channel.low + (channel.high - channel.low) * wave;
      const db = channel.db <= MIN_DB ? MIN_DB : source + channel.db;
      channel.fill.style.transform = `scaleX(${scale(db).toFixed(3)})`;
      for (const place of PLACES) {
        const on = channel.sends.has(place.id) && channel.db > MIN_DB;
        if (on) power.set(place.id, power.get(place.id) + 10 ** (db / 10));
        channel.lines.get(place.id).style.opacity = on ? (0.22 + 0.78 * scale(db)).toFixed(2) : 0;
      }
    });
    for (const place of PLACES) {
      const sum = power.get(place.id);
      place.fill.style.transform = `scaleX(${(sum ? scale(10 * Math.log10(sum)) : 0).toFixed(3)})`;
    }
  }

  patch.append(lines, channelList, placeList);
  PLACES.forEach(describe);

  // Moves only while it's on screen, and not at all for people who ask for less motion
  let running = false;
  let visible = false;
  let paused = false;
  let last = 0;
  const calm = matchMedia("(prefers-reduced-motion: reduce)");
  function frame(now) {
    if (!running) return;
    time += Math.min(0.1, (now - last) / 1000);
    last = now;
    draw();
    requestAnimationFrame(frame);
  }
  const pause = el("button", "pause", "Pause the meters");
  pause.type = "button";
  pause.addEventListener("click", () => {
    paused = !paused;
    pause.textContent = paused ? "Play the meters" : "Pause the meters";
    update();
  });
  document.getElementById("demo-head").append(pause);

  function update() {
    pause.hidden = calm.matches;
    const run = visible && !paused && !calm.matches;
    if (run && !running) {
      running = true;
      last = performance.now();
      requestAnimationFrame(frame);
    } else if (!run) {
      running = false;
    }
  }
  new IntersectionObserver((entries) => {
    visible = entries[entries.length - 1].isIntersecting;
    update();
  }).observe(patch);
  calm.addEventListener("change", update);

  const resized = new ResizeObserver(layout);
  resized.observe(patch);
  for (const place of PLACES) resized.observe(place.card);
  layout();
  draw();
})();
