import { test } from "node:test";
import assert from "node:assert/strict";
import { convertHeic, isHeic, jpegName, fit, MAX_EDGE } from "../../src/web/wwwroot/js/heic.js";

const file = (name, type) => ({ name, type });

test("HEIC is spotted by type or by name, since some browsers leave the type blank", () => {
  assert.ok(isHeic(file("IMG_1.HEIC", "")));
  assert.ok(isHeic(file("photo", "image/heif")));
  assert.ok(!isHeic(file("IMG_1.jpg", "image/jpeg")));
});

test("HEIC photos are swapped for JPEGs in place, and ones the browser can't open are counted", async () => {
  const jpeg = file("a.jpg", "image/jpeg");
  const png = file("b.png", "image/png");
  const openable = file("a.heic", "image/heic");
  const unreadable = file("c.heic", "image/heic");
  const { files, skipped } = await convertHeic([openable, png, unreadable], async (f) => (f === openable ? jpeg : null));
  assert.deepEqual(files, [jpeg, png]);
  assert.equal(skipped, 1);
});

test("the JPEG keeps the photo's name", () => {
  assert.equal(jpegName("IMG_0042.HEIC"), "IMG_0042.jpg");
  assert.equal(jpegName(".heic"), "photo.jpg");
});

test("large photos are scaled down to the longest edge and small ones are left alone", () => {
  assert.deepEqual(fit(8064, 6048), { width: MAX_EDGE, height: 3024 });
  assert.deepEqual(fit(3024, 4032), { width: 3024, height: 4032 });
  assert.deepEqual(fit(320, 400), { width: 320, height: 400 });
});
