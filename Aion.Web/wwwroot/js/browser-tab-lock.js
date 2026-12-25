// Resolves to false when another tab still holds the lock after the wait, which outlasts a page being reloaded.
export function claim(waitMs) {
    if (!navigator.locks) return true;

    return new Promise(resolve => {
        const heldUntilThePageCloses = () => {
            resolve(true);
            return new Promise(() => {});
        };

        navigator.locks
            .request('aion', { signal: AbortSignal.timeout(waitMs) }, heldUntilThePageCloses)
            .catch(error => resolve(error?.name !== 'TimeoutError'));
    });
}
