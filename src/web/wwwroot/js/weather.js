// Mirrors WeatherService.PrecipWord in src/api/features/Today.cs, so a snowy day never reads as a chance of rain.
export function precipWord(summary, high, low) {
  const sky = (summary ?? "").split(",")[0].trim().toLowerCase();
  if (sky.startsWith("snow")) return "snow";
  if (["rain", "drizzle", "showers", "thunderstorms"].includes(sky)) return high != null && high <= 1 ? "snow" : "rain";
  if (high == null || low == null) return "precipitation";
  if (high <= 1) return "snow";
  return low <= 1 ? "rain or snow" : "rain";
}

// "40% chance of snow", or nothing when the chance is too small to plan around.
export function precipText(chance, summary, high, low) {
  if (chance == null || chance < 0.2) return null;
  return `${Math.round(chance * 100)}% chance of ${precipWord(summary, high, low)}`;
}

// Temperatures are kept in Celsius and shown in Fahrenheit. Mirrors WeatherContext.Fahrenheit in Styling.cs.
export const fahrenheit = (celsius) => Math.round((celsius * 9) / 5 + 32);

// Today's weather in one line: "Winter · Cloudy · 59°F high, 30° low · 30% chance of rain". The sky only comes from a
// real forecast; typical weather has no sky of its own. Degrees round the way the server's reasons do.
export function weatherLine(w, season) {
  if (!w) return "";
  const cap = (s) => (s ? s.charAt(0).toUpperCase() + s.slice(1) : null);
  const sky = w.isForecast ? (w.summary ?? "").split(",")[0].trim() : "";
  const word = w.precipWord ?? precipWord(w.summary, w.tempHighC, w.tempLowC);
  const wet = w.precipChance >= 0.2 ? `${Math.round(w.precipChance * 100)}% chance of ${word}` : null;
  // "Rain · … · 77% chance of rain" says rain twice, so the sky goes when the chance already names it.
  const saysIt = wet && sky.toLowerCase().includes(word.split(" ")[0]);
  return [cap(season), saysIt ? null : cap(sky), `${fahrenheit(w.tempHighC)}°F high, ${fahrenheit(w.tempLowC)}° low`, wet].filter(Boolean).join(" · ");
}

// The same weather as weatherLine, in parts for the compact row on Today: an icon for the sky, "59° / 31°", and the
// chance of rain or snow when it's worth planning around. `spoken` is the full sentence for screen readers.
export function weatherParts(w) {
  if (!w) return null;
  const sky = w.isForecast ? (w.summary ?? "").split(",")[0].trim() : "";
  const s = sky.toLowerCase();
  const kind = !sky ? "typical"
    : s.startsWith("snow") ? "snow"
    : ["rain", "drizzle", "showers", "thunderstorms"].includes(s) ? "rain"
    : s === "clear" ? "clear"
    : s.startsWith("partly") ? "partly"
    : "cloud";
  const high = fahrenheit(w.tempHighC);
  const low = fahrenheit(w.tempLowC);
  const word = w.precipWord ?? precipWord(w.summary, w.tempHighC, w.tempLowC);
  const chance = w.precipChance >= 0.2 ? Math.round(w.precipChance * 100) : null;
  const spoken = [sky || null, `high ${high}°F, low ${low}°F`, chance != null ? `${chance}% chance of ${word}` : null]
    .filter(Boolean).join(", ");
  return { kind, sky, high, low, chance, word, spoken: spoken.charAt(0).toUpperCase() + spoken.slice(1) };
}
