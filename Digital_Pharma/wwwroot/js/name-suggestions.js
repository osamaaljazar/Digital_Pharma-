(() => {
    function normalize(value) {
        return value.toLowerCase().normalize('NFKD').replace(/\p{M}/gu, '')
            .replace(/ى/g, 'ي').replace(/ة/g, 'ه').trim();
    }

    function distance(first, second) {
        let previous = Array.from({ length: second.length + 1 }, (_, index) => index);
        for (let row = 1; row <= first.length; row++) {
            const next = [row];
            for (let col = 1; col <= second.length; col++) {
                next[col] = Math.min(next[col - 1] + 1, previous[col] + 1,
                    previous[col - 1] + Number(first[row - 1] !== second[col - 1]));
            }
            previous = next;
        }
        return previous[second.length];
    }

    function rank(name, query) {
        const candidate = normalize(name);
        if (candidate === query) return -1;
        if (candidate.startsWith(query)) return 0;
        if (candidate.includes(query)) return 1;
        if (query.length < 4) return -1;

        const matches = query.split(/\s+/).every(word => candidate.split(/[\s-]+/).some(part =>
            part.startsWith(word) || (word.length >= 4 && distance(word, part) <= (word.length >= 6 ? 2 : 1))));
        return matches ? 2 : -1;
    }

    document.querySelectorAll('[data-name-suggest-url], [data-name-suggest-list]').forEach(input => {
        const local = document.getElementById(input.dataset.nameSuggestList);
        const names = local ? Array.from(local.options, option => option.value) : null;
        const list = document.createElement('div');
        list.className = 'name-suggestions';
        list.id = input.id + '-suggestions-popup';
        list.role = 'listbox';
        list.setAttribute('aria-label', 'الاقتراحات');
        list.hidden = true;
        input.after(list);
        input.parentElement.classList.add('name-suggestions-anchor');
        input.removeAttribute('list');
        input.autocomplete = 'off';
        input.setAttribute('role', 'combobox');
        input.setAttribute('aria-autocomplete', 'list');
        input.setAttribute('aria-controls', list.id);
        input.setAttribute('aria-expanded', 'false');

        let active = -1;
        let timer;
        let pending;

        function close() {
            clearTimeout(timer);
            pending?.abort();
            list.hidden = true;
            list.replaceChildren();
            active = -1;
            input.setAttribute('aria-expanded', 'false');
            input.removeAttribute('aria-activedescendant');
        }

        function choose(name) {
            input.value = name;
            input.dispatchEvent(new Event('input', { bubbles: true }));
            input.dispatchEvent(new Event('change', { bubbles: true }));
            close();
        }

        function show(values, query) {
            const matches = [...new Set(values)].map(name => ({ name, rank: rank(name, query) }))
                .filter(option => option.rank >= 0).sort((a, b) => a.rank - b.rank).slice(0, 8);
            matches.forEach(({ name }, index) => {
                const option = document.createElement('div');
                option.id = list.id + '-' + index;
                option.role = 'option';
                option.setAttribute('aria-selected', 'false');
                option.textContent = name;
                option.dir = 'auto';
                option.addEventListener('pointerdown', event => event.preventDefault());
                option.addEventListener('click', () => choose(name));
                list.append(option);
            });
            list.hidden = matches.length === 0;
            input.setAttribute('aria-expanded', String(!list.hidden));
        }

        input.addEventListener('input', event => {
            close();
            const term = input.value.trim();
            const query = normalize(term);
            if (event.isComposing || query.length < 2 || query.length > 100) return;
            if (names) {
                show(names, query);
                return;
            }

            timer = setTimeout(async () => {
                const request = new AbortController();
                pending = request;
                try {
                    const url = new URL(input.dataset.nameSuggestUrl, window.location.href);
                    url.searchParams.set('q', term);
                    const response = await fetch(url, { signal: request.signal });
                    if (!response.ok) return;
                    const values = await response.json();
                    if (!request.signal.aborted) show(values, query);
                } catch {
                    // Search remains available when the suggestion service cannot respond.
                }
            }, 320);
        });

        input.addEventListener('blur', close);
        input.addEventListener('keydown', event => {
            if (event.key === 'Escape' && !list.hidden) {
                event.preventDefault();
                close();
            }
            if (list.hidden || event.isComposing) return;
            if (event.key === 'Enter' && active >= 0) {
                event.preventDefault();
                choose(list.children[active].textContent);
            } else if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
                event.preventDefault();
                if (active >= 0) list.children[active].setAttribute('aria-selected', 'false');
                const last = list.children.length - 1;
                active = event.key === 'ArrowDown' ? (active >= last ? 0 : active + 1) : (active <= 0 ? last : active - 1);
                const option = list.children[active];
                option.setAttribute('aria-selected', 'true');
                input.setAttribute('aria-activedescendant', option.id);
                option.scrollIntoView({ block: 'nearest' });
            }
        });
    });
})();
