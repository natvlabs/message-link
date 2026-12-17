# Google Messages media

[Google Messages](../PROVIDERS.md#google-messages) summarizes the service limits.

## Library behavior

From the pinned `mautrix-gmessages` (`pkg/libgm/media.go`, `pkg/connector/handlematrix.go` `ConvertMatrixMessage`,
`pkg/connector/handlegmessages.go` `convertGoogleMedia`): `DownloadMedia` authenticates and decrypts by media id and key;
`UploadMedia` encrypts and returns a `MediaContent`, which `SendMessage` embeds with optional text in one `MessageInfo`
array. libgm buffers whole HTTP bodies, so the helper can check sizes before and after a download but cannot cap one
mid-stream. Older history follows the response cursor; the oldest-message fallback converts microseconds to
milliseconds, as upstream does.

## Captions are sent separately

A photo and caption in one `SendMessageRequest` (media then text, as upstream `ConvertMatrixMessage` sends them) left
the phone with the text pending and no photo, in both of two tries. Google Messages therefore reports no caption
support: the photo goes alone and the words follow as their own tracked message.

## Photo sets and arriving photos

Read frame by frame from a screen recording, against `app.log`.

Sending four photos: Google takes them one `ui.sendMedia` at a time, about 2 s each (upload, then send). Each receipt is
a transaction id; the photo's copy arrives 250-450 ms later under its own message id, carrying that id as `TmpId`. Its
media has no width or height (libgm `UploadMedia` fills no `Dimensions`) and is a preview (`FullSize` false) until
Google finishes, when its media id, and so the helper's hashed attachment id, changes. About a second after landing,
each copy also gains a thumbnail, which is another new hashed id while it is still a preview. Copies are recognized by
`ChatMessage.PendingId` (the receipt's `google-direct:pending:<txn>`), never by time.

Google shows one message per photo on the phone and the web. Message Link never stacks Google photos and sends the caption last.

Receiving one photo: the message first arrives while the phone is still downloading it (`downloading`, no
dimensions), then about a second later with its real dimensions and an inline preview or thumbnail, then in full
under new ids about 2.5 s after it arrived. One tile takes all stages without a futile read during `downloading`
(`media resized in place`, `media preview softened`, `media preview upgraded in place`, `media upgraded in place`).
The inline preview comes under the id the photo was `downloading` under, since the id is made of the media and thumbnail
ids and both are still empty. A client therefore reads again when the availability changes, not only the id.
Messenger's photos show at once by comparison, because its attachments come with dimensions and a CDN preview the
helper fetches directly.

On live incoming arrivals (`!IsOld`, `INCOMING_*` excluding deleted), the helper starts `GetFullSizeImage`
asynchronously without blocking preview reads (merging any returned full-size media onto the newest known message so a
late reply never overwrites a move or deletion, and logging `fullsize outcome= ms=`), serves inline `MediaData` directly
without taking a download slot, prefetches Stage 2B thumbnails and Stage 3 originals under the attachment's media id
while leaving foreground download headroom, and waits up to 5 s in `mediaRead` so ordinary downloads return on their
first read instead of sleeping 500 ms between polls. When the full-size photo of a finished message reaches the server,
`GoogleMediaBackend` warms its memory and disk caches in the background from the reporting helper (never reconnecting or
re-learning) so later reads hit cache immediately. That covers photos that arrive, photos sent from another device, and
the newest 24 in 15 minutes of those a catch-up brings after a reconnect or a restart.

`AttachmentIdentity.SameMediaOrUpgrade` keeps the tile when the full-size media ID changes the hash. Rebuilding it made the picture blink.
