param(
    [string]$InputPath = ".\players.json",
    [string]$OutputPath = ".\players-scatterplot.html"
)

$ErrorActionPreference = "Stop"
$data = Get-Content -LiteralPath $InputPath -Raw | ConvertFrom-Json
$playerJson = ($data.players | ConvertTo-Json -Depth 20 -Compress).Replace("</", "<\/")

$template = @'
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>Squad Goals by Appearances</title>
  <style>
    :root { color-scheme: light; font-family: Inter, ui-sans-serif, system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif; }
    * { box-sizing: border-box; }
    body { margin: 0; background: #f4f5f2; color: #20241f; }
    main { width: min(1400px, 100%); margin: 0 auto; padding: 28px clamp(16px, 3vw, 44px) 40px; }
    header { display: flex; align-items: end; justify-content: space-between; gap: 24px; margin-bottom: 18px; }
    h1 { margin: 0; font-size: clamp(24px, 3vw, 38px); font-weight: 720; letter-spacing: 0; }
    .summary { margin: 6px 0 0; color: #5d655c; font-size: 14px; }
    .legend { display: flex; flex-wrap: wrap; gap: 8px 16px; font-size: 12px; color: #525a51; }
    .legend span { display: inline-flex; align-items: center; gap: 6px; }
    .swatch { width: 9px; height: 9px; border-radius: 50%; }
    .chart-shell { position: relative; min-height: 620px; border: 1px solid #d8ddd5; background: #fff; border-radius: 6px; overflow: hidden; }
    svg { display: block; width: 100%; height: max(620px, calc(100vh - 180px)); }
    .grid { stroke: #e7eae5; stroke-width: 1; }
    .axis { stroke: #697167; stroke-width: 1.2; }
    .tick { fill: #687066; font-size: 12px; }
    .axis-label { fill: #30362f; font-size: 14px; font-weight: 650; }
    .point { stroke: #fff; stroke-width: 2; cursor: pointer; transition: r 120ms ease, opacity 120ms ease; }
    .point:hover, .point:focus { r: 8; outline: none; }
    .label { fill: #30362f; font-size: 11px; pointer-events: none; paint-order: stroke; stroke: #fff; stroke-width: 4px; stroke-linejoin: round; }
    .tooltip { position: absolute; display: none; pointer-events: none; min-width: 190px; padding: 10px 12px; border: 1px solid #cbd1c8; border-radius: 5px; background: #fff; box-shadow: 0 8px 24px rgba(36, 43, 34, .15); font-size: 13px; line-height: 1.45; }
    .tooltip strong { display: block; margin-bottom: 3px; font-size: 14px; }
    @media (max-width: 760px) { header { align-items: start; flex-direction: column; } .chart-shell { min-height: 520px; } svg { height: 520px; } .label { display: none; } }
  </style>
</head>
<body>
  <main>
    <header>
      <div>
        <h1>Goals by appearances</h1>
        <p class="summary" id="summary"></p>
      </div>
      <div class="legend" aria-label="Position groups">
        <span><i class="swatch" style="background:#59636f"></i>Goalkeeper</span>
        <span><i class="swatch" style="background:#16877a"></i>Defender</span>
        <span><i class="swatch" style="background:#b12a72"></i>Midfielder</span>
        <span><i class="swatch" style="background:#d45528"></i>Forward</span>
      </div>
    </header>
    <section class="chart-shell" aria-label="Goals by appearances scatterplot">
      <svg id="chart" role="img" aria-labelledby="chart-title chart-description"></svg>
      <div class="tooltip" id="tooltip"></div>
    </section>
  </main>
  <script>
    const rawPlayers = __PLAYER_DATA__;
    const players = rawPlayers.map(player => ({
      name: player.Player || player.name || "Unknown",
      position: player.Position || player.position || "",
      rawApps: player.Apps || player.appearances || "0",
      appearances: [...String(player.Apps || player.appearances || "0").matchAll(/\d+/g)]
        .reduce((total, match) => total + Number(match[0]), 0),
      goals: Number.parseInt(player.Gls || player.goals || "0", 10) || 0
    }));

    const svg = document.getElementById("chart");
    const tooltip = document.getElementById("tooltip");
    const shell = document.querySelector(".chart-shell");
    const width = 1200;
    const height = 680;
    const margin = { top: 34, right: 40, bottom: 72, left: 76 };
    const plotWidth = width - margin.left - margin.right;
    const plotHeight = height - margin.top - margin.bottom;
    const maxApps = Math.max(10, Math.ceil(Math.max(...players.map(p => p.appearances)) / 10) * 10);
    const maxGoals = Math.max(5, Math.ceil(Math.max(...players.map(p => p.goals)) / 5) * 5);
    const x = value => margin.left + value / maxApps * plotWidth;
    const y = value => margin.top + plotHeight - value / maxGoals * plotHeight;
    const ns = "http://www.w3.org/2000/svg";

    svg.setAttribute("viewBox", `0 0 ${width} ${height}`);
    svg.innerHTML = '<title id="chart-title">Squad goals by total appearances</title><desc id="chart-description">Each point is a player. Substitute appearances in parentheses are added to starts.</desc>';
    document.getElementById("summary").textContent = `${players.length} players · substitute appearances are included in totals`;

    function add(tag, attributes, text) {
      const element = document.createElementNS(ns, tag);
      for (const [key, value] of Object.entries(attributes)) element.setAttribute(key, value);
      if (text !== undefined) element.textContent = text;
      svg.appendChild(element);
      return element;
    }

    for (let value = 0; value <= maxApps; value += 10) {
      add("line", { x1: x(value), y1: margin.top, x2: x(value), y2: margin.top + plotHeight, class: "grid" });
      add("text", { x: x(value), y: margin.top + plotHeight + 24, "text-anchor": "middle", class: "tick" }, value);
    }
    for (let value = 0; value <= maxGoals; value += 5) {
      add("line", { x1: margin.left, y1: y(value), x2: margin.left + plotWidth, y2: y(value), class: "grid" });
      add("text", { x: margin.left - 14, y: y(value) + 4, "text-anchor": "end", class: "tick" }, value);
    }
    add("line", { x1: margin.left, y1: margin.top + plotHeight, x2: margin.left + plotWidth, y2: margin.top + plotHeight, class: "axis" });
    add("line", { x1: margin.left, y1: margin.top, x2: margin.left, y2: margin.top + plotHeight, class: "axis" });
    add("text", { x: margin.left + plotWidth / 2, y: height - 20, "text-anchor": "middle", class: "axis-label" }, "Total appearances");
    add("text", { x: 20, y: margin.top + plotHeight / 2, transform: `rotate(-90 20 ${margin.top + plotHeight / 2})`, "text-anchor": "middle", class: "axis-label" }, "Goals");

    function color(position) {
      if (/^GK/.test(position)) return "#59636f";
      if (/^(D|WB)/.test(position)) return "#16877a";
      if (/^(M|DM|AM)/.test(position)) return "#b12a72";
      return "#d45528";
    }

    const occupied = new Map();
    for (const player of players) {
      const cx = x(player.appearances);
      const cy = y(player.goals);
      const key = `${player.appearances}:${player.goals}`;
      const overlap = occupied.get(key) || 0;
      occupied.set(key, overlap + 1);
      const offsetX = overlap * 7;
      const offsetY = overlap * -7;
      const point = add("circle", {
        cx: cx + offsetX, cy: cy + offsetY, r: 6, fill: color(player.position), class: "point", tabindex: 0,
        "aria-label": `${player.name}: ${player.appearances} appearances, ${player.goals} goals`
      });
      add("text", { x: cx + offsetX + 9, y: cy + offsetY - 8, class: "label" }, player.name);

      const show = event => {
        tooltip.innerHTML = `<strong>${player.name}</strong>${player.position || "Position unavailable"}<br>Appearances: ${player.rawApps} → <b>${player.appearances}</b><br>Goals: <b>${player.goals}</b>`;
        tooltip.style.display = "block";
        const rect = shell.getBoundingClientRect();
        const clientX = event.clientX || rect.left + (cx / width) * rect.width;
        const clientY = event.clientY || rect.top + (cy / height) * rect.height;
        tooltip.style.left = `${Math.min(rect.width - 215, Math.max(8, clientX - rect.left + 14))}px`;
        tooltip.style.top = `${Math.max(8, clientY - rect.top - 82)}px`;
      };
      point.addEventListener("mouseenter", show);
      point.addEventListener("mousemove", show);
      point.addEventListener("focus", show);
      point.addEventListener("mouseleave", () => tooltip.style.display = "none");
      point.addEventListener("blur", () => tooltip.style.display = "none");
    }
  </script>
</body>
</html>
'@

$html = $template.Replace("__PLAYER_DATA__", $playerJson)
$resolvedOutput = [System.IO.Path]::GetFullPath((Join-Path (Get-Location) $OutputPath))
[System.IO.File]::WriteAllText($resolvedOutput, $html, [System.Text.UTF8Encoding]::new($false))
Write-Output $resolvedOutput
