window.transactionsEditor = {
    pendingInput(root, expected) {
        if (!root) return false;
        for (const field of root.querySelectorAll('[data-finop-field]')) {
            const key = field.getAttribute('data-finop-field');
            if (!key || !Object.prototype.hasOwnProperty.call(expected, key)) continue;
            const input = field.querySelector('input,textarea');
            if (input && input.value !== expected[key]) return true;
        }
        return false;
    },
    async deliverResult(callback, control, key, value) {
        if (!key) return false;
        const target = new URL(callback, window.location.href);
        if (target.origin !== window.location.origin) return false;
        const form = document.createElement('form');
        form.method = 'post';
        form.action = target.href;
        const fields = {
            control, escaped: '1', multiReturn: '1',
            value: value === 0 ? '0' : escape(JSON.stringify(value))
        };
        if (key) fields.callbackkey = key;
        for (const [name, content] of Object.entries(fields)) {
            const input = document.createElement('input');
            input.type = 'hidden';
            input.name = name;
            input.value = content;
            form.appendChild(input);
        }
        try {
            const response = await fetch(target.href, {
                method: 'POST', body: new URLSearchParams(new FormData(form)), credentials: 'same-origin',
                headers: { 'X-Clay-Confirm': '1' }
            });
            return response.ok && !response.redirected;
        } catch {
            return false;
        }
    },
    _columnDropWatchers: new WeakMap(),
    watchColumnDrops(root, reference) {
        if (!root || this._columnDropWatchers.has(root)) return;
        const observer = new MutationObserver(() => {
            requestAnimationFrame(() => reference.invokeMethodAsync('SaveColumnOrderAfterDrop').catch(() => {}));
        });
        observer.observe(root, { childList: true, subtree: true });
        this._columnDropWatchers.set(root, observer);
    },
    unwatchColumnDrops(root) {
        const observer = root && this._columnDropWatchers.get(root);
        if (!observer) return;
        observer.disconnect();
        this._columnDropWatchers.delete(root);
    },
    async refreshParent(registrationId) {
        const opener = window.opener;
        if (!opener) return null;
        if (opener.closed || !opener.clayFormWindow?.refreshOpenedChild) return false;
        return await opener.clayFormWindow.refreshOpenedChild(window, registrationId);
    },
    close(fallback) {
        if (window.opener && !window.opener.closed) {
            window.close();
            setTimeout(() => { if (!window.closed) location.assign(fallback); }, 100);
        } else {
            location.assign(fallback);
        }
    }
};
