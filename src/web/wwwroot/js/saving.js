// Saves that can't lose edits made while the request is in flight.
//
// snapshot() describes the local state that send() is about to save. When the response lands and the snapshot
// still matches, apply(res) replaces local state with the server's copy. When the person edited in the meantime,
// adopt(res) takes only the server's bookkeeping (id, version) and the newer edits are sent again, so they're
// neither overwritten nor wrongly marked saved. Resolves true when the latest local state is saved, false when
// edits kept arriving and some are still unsaved.
export async function saveLatest({ snapshot, send, apply, adopt = () => {}, attempts = 3 }) {
  for (let attempt = 1; ; attempt++) {
    const before = snapshot();
    const res = await send();
    if (snapshot() === before) {
      apply(res);
      return true;
    }
    adopt(res);
    if (attempt >= attempts) return false;
  }
}

// Runs saves one after another, so each one builds its request from the state the previous one left behind.
export function serialized() {
  let tail = Promise.resolve();
  return (task) => {
    const run = tail.then(task, task);
    tail = run.catch(() => {});
    return run;
  };
}
