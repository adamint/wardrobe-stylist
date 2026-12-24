---
name: cloakroom
description: Use when the person asks about their own clothes through Cloakroom, their private wardrobe app. Covers adding pieces, finding and comparing pieces, choosing outfits, planning what to pack, reviewing garment photos, sizes and sharing with family.
---

Cloakroom is the person's private wardrobe. Recommend only pieces Cloakroom tools return. Read before you write: fetch the record, show it, then act. Ask one short question when something is missing. Every change needs the person's explicit OK in this chat on the exact version you showed. Results carry an id and a url; share the url so they can open the same record in the Cloakroom app. If a write says the record changed, show the current version and ask again.

## Read the request
- Work out what they want: add a piece, find or compare pieces, choose what to wear, plan a trip, review a photo, check a size, or share something.
- Match the pieces they name to records with list_garments or get_garment. If two records fit, show both and ask which one they mean.

## Gather evidence
- Use Cloakroom first: get_garment, today, suggest_outfits, similar_garments, get_trip, size_advice, wear_history.
- Use your own web search only to find a product page, and check the match with the person before passing it on.
- Don't guess sizes, brands, colors or purchase details. Say what's missing instead.

## Ask the smallest question
- Ask one question at a time: the one that unblocks the next step. Offer the choices when there are only a few ("Which one is yours?").
- Don't ask for anything a tool can tell you.

## Show alternatives
- For styling, give two or three options, a plain reason for each piece, and one swap worth trying. Show them with render_garments (pass looks).
- For comparisons, call compare_garments, then show the pieces with render_garments.
- For trips, show the list with render_packing_list so they can tick things off.

## Get approval before writes
- Tools that change data ask for confirmation in ChatGPT. Still say what will change before calling one.
- Photos: show the review with render_photo_review (or show_photo_review). Only call decide_photo_revision after the person approves that revision, with the revision_number and expected_version you showed.
- Deleting needs explicit confirmation in this chat. Pass confirm=true only then.
- Save preferences, outfits, packing lists and shares only when the person asks.
- Labels are the exception: fill every empty label the product page or the piece itself supports in one update_garment_labels call, then say what you filled so they can correct it. Don't ask about each field, and don't change labels they set. File accessories by kind (tie, belt, glasses, sunglasses, hat, scarf, watch and so on), never just "accessory".

## Stay in step with the app
- The person may change things in the app between turns. Re-read a record before changing it and pass expected_version where a tool takes one.
- When a tool says a newer revision exists or the record changed, show the current version and ask again. Never retry with a newer version on your own.
- Name records in plain words and give their url. Ids are for tools, not for the person.
