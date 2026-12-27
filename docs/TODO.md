# TODO

## Reliability and performance

- [ ] Enforce the favicon download size limit while streaming. Check the declared length when headers arrive and cap the bytes read even when the length is unknown.
- [ ] Reuse successful favicon lookups for entries with the same full URL within a bulk run.
- [ ] Download and validate a small set of top-ranked candidates before choosing an icon. Include actual image dimensions when ranking candidates that lack size metadata.
- [ ] Evaluate fallback candidates before assigning a tiny icon that might immediately be replaced.
- [ ] Preserve original candidate scores in diagnostics when applying selection adjustments.
- [ ] Evaluate transparent-margin trimming for raster icons. SVG normalization already trims excessive transparent margins.
- [ ] Review the 12-second discovery budget and shorter probe timeouts against slow sites.

## Feature ideas

- [ ] Add favicon extraction to the group context menu.
- [ ] Offer optional automatic favicon lookup when creating an entry.

## Done

- [x] Extract favicons for multiple selected entries.
- [x] Extract Android app icons from `androidapp://` URLs.
- [x] Prompt for a URL when extracting for a single entry with no URL or Android package.
