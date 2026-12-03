const fs = require("node:fs");
const path = require("node:path");
const root = path.resolve(__dirname, "../VPN Scanner");
const scratch = path.join(root, "obj");
const output = path.join(root, "Assets", "World");
const artwork = path.join(scratch, "flag-source", "country-flags-main", "svg");
const { Resvg } = require(path.join(scratch, "asset-tools", "node_modules", "@resvg", "resvg-js"));
const read = file => JSON.parse(fs.readFileSync(path.join(scratch, file), "utf8"));
const europe = "EU AL AD AT BY BE BA BG HR CY CZ DK EE FI FR DE GR HU IS IE IT XK LV LI LT LU MT MD MC ME NL MK NO PL PT RO RU SM RS SK SI ES SE CH TR UA GB VA".split(" ");
const asia = "AF AM AZ BH BD BT BN KH CN CY GE IN ID IR IQ JP JO KZ KW KG LA LB MY MV MN MM NP KP OM PK PS PH QA RU SA SG KR LK SY TW TJ TH TL TR TM AE UZ VN YE HK MO".split(" ");
const excludedCodes = new Set(["IL"]);
const groupNames = ["europe", "asia", "us-world"];
const columns = 12;
const width = 48;
const height = 36;
const labels = new Map();
const shapes = new Map();
const naturalCode = info => [info.ISO_A2_EH, info.ISO_A2].find(value => /^[A-Z]{2}$/.test(value));
const aliases = new Intl.DisplayNames(["en"], { type: "region" });

// Prefer country-level label anchors from natural-earth.geojson first so multi-unit countries stay centered on their main territory.
for (const feature of read("natural-earth.geojson").features) {
  const info = feature.properties;
  const code = naturalCode(info);
  if (!code || excludedCodes.has(code)) continue;
  if (typeof info.LABEL_X === "number" && typeof info.LABEL_Y === "number")
    labels.set(code, [info.LABEL_X, info.LABEL_Y]);
}

for (const feature of read("map-units.geojson").features) {
  const info = feature.properties;
  if (info.ADM0_A3 === "ATA") continue;
  const rawCode = naturalCode(info);
  const code = rawCode && excludedCodes.has(rawCode) ? "PS" : rawCode;
  if (code && !labels.has(code) && typeof info.LABEL_X === "number" && typeof info.LABEL_Y === "number" &&
      (!labels.has(code) || info.ADM0_A3 === info.SU_A3))
    labels.set(code, [info.LABEL_X, info.LABEL_Y]);
  const shapeKey = code ?? info.ADM0_A3;
  const polygons = feature.geometry.type === "Polygon" ? [feature.geometry.coordinates] : feature.geometry.coordinates;
  const rings = polygons.map(polygon => polygon[0].map(point => point.map(value => Math.round(value * 1000) / 1000)));
  if (!shapes.has(shapeKey)) shapes.set(shapeKey, []);
  shapes.get(shapeKey).push(...rings);
}

const codes = fs.readdirSync(artwork).filter(file => /^[a-z]{2}\.svg$/.test(file))
  .map(file => file.slice(0, 2).toUpperCase())
  .filter(code => !excludedCodes.has(code));
const other = ["US", ...codes.filter(code => code !== "US" && !europe.includes(code) && !asia.includes(code))];
const index = new Map();
fs.mkdirSync(output, { recursive: true });
for (const [group, countries] of [europe, asia, other].entries()) {
  const distinct = [...new Set(countries)];
  const tiles = distinct.map((code, cell) => {
    if (!index.has(code)) index.set(code, [group, cell]);
    const raster = new Resvg(fs.readFileSync(path.join(artwork, code.toLowerCase() + ".svg")), {
      fitTo: { mode: "width", value: 88 }
    }).render().asPng();
    return `<image x="${cell % columns * width + 2}" y="${Math.floor(cell / columns) * height + 2}" width="44" height="32" href="data:image/png;base64,${raster.toString("base64")}"/>`;
  });
  const atlas = `<svg xmlns="http://www.w3.org/2000/svg" width="${columns * width}" height="${Math.ceil(tiles.length / columns) * height}">${tiles.join("")}</svg>`;
  fs.writeFileSync(path.join(output, groupNames[group] + ".png"), new Resvg(atlas).render().asPng());
}
for (const [code, longitude, latitude] of [["SG",103.82,1.35],["HK",114.17,22.32],["MO",113.54,22.2],["VA",12.45,41.9],["SM",12.46,43.94],["MC",7.42,43.74],["LI",9.55,47.14],["AD",1.6,42.55],["MT",14.4,35.9],["MV",73.5,4.2],["BH",50.55,26.05],["XK",20.9,42.6]]) {
  if (!labels.has(code)) labels.set(code, [longitude, latitude]);
}
const data = {
  countries: [...index].map(([code, tile]) => [code, aliases.of(code), labels.get(code) ?? null, ...tile]),
  shapes: [...shapes].map(([code, rings]) => [code, rings])
};
fs.writeFileSync(path.join(output, "world.json"), JSON.stringify(data));
console.log(`Generated 3 atlases, ${index.size} flags, ${labels.size} country locations and ${shapes.size} outlines.`);
