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
