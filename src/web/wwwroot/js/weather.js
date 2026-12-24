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

// Today's weather in one line: "Winter · Cloudy · 15°C high, -1° low · 30% chance of rain". The sky only comes from a
// real forecast; typical weather has no sky of its own. Degrees round the way the server's reasons do.
export function weatherLine(w, season) {
  if (!w) return "";
  const cap = (s) => (s ? s.charAt(0).toUpperCase() + s.slice(1) : null);
  const sky = w.isForecast ? (w.summary ?? "").split(",")[0].trim() : "";
  const word = w.precipWord ?? precipWord(w.summary, w.tempHighC, w.tempLowC);
  const wet = w.precipChance >= 0.2 ? `${Math.round(w.precipChance * 100)}% chance of ${word}` : null;
  // "Rain · … · 77% chance of rain" says rain twice, so the sky goes when the chance already names it.
  const saysIt = wet && sky.toLowerCase().includes(word.split(" ")[0]);
  return [cap(season), saysIt ? null : cap(sky), `${Math.round(w.tempHighC)}°C high, ${Math.round(w.tempLowC)}° low`, wet].filter(Boolean).join(" · ");
}
