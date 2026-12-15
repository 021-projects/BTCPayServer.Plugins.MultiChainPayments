// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

const chains = window.mcpayChains;
if (!Array.isArray(chains) || chains.length === 0) {
    throw new Error('MultiChainPayments asset picker chains were not rendered.');
}

// MCPL-AD-COMPONENT-BEGIN
const sponsoredLinks = (Array.isArray(window.mcpaySponsoredCheckoutLinks)
    ? window.mcpaySponsoredCheckoutLinks
    : [])
    .filter(link =>
        link &&
        typeof link.title === 'string' &&
        link.title.trim() &&
        typeof link.url === 'string' &&
        typeof link.style === 'string')
    .flatMap(link => {
        try {
            const url = new URL(link.url);
            if (url.protocol !== 'http:' && url.protocol !== 'https:') return [];
            return [{
                ...link,
                url: url.href,
                chainKey: typeof link.chainKey === 'string' ? link.chainKey.toLowerCase() : null,
                tokenCode: typeof link.tokenCode === 'string' ? link.tokenCode.toLowerCase() : null
            }];
        } catch {
            return [];
        }
    });
// MCPL-AD-COMPONENT-END

document.querySelectorAll('.btcpay-pill').forEach(pill => {
    pill.style.display = 'none';
});

// MCPL-AD-COMPONENT-BEGIN
function updateSponsoredLinks(picker, coin) {
    const chainKey = typeof picker.selectedChainId === 'string'
        ? picker.selectedChainId.toLowerCase()
        : null;
    const tokenCode = typeof coin?.code === 'string' ? coin.code.toLowerCase() : null;
    const matches = sponsoredLinks
        .map((link, index) => ({ link, index }))
        .filter(({ link }) =>
            (!link.chainKey || link.chainKey === chainKey) &&
            (!link.tokenCode || link.tokenCode === tokenCode))
        .sort((left, right) =>
            (Number(Boolean(right.link.chainKey)) + Number(Boolean(right.link.tokenCode))) -
            (Number(Boolean(left.link.chainKey)) + Number(Boolean(left.link.tokenCode))) ||
            left.index - right.index);

    let container = document.getElementById('mcpay-sponsored-checkout-links');
    if (matches.length === 0) {
        container?.replaceChildren();
        if (container) container.hidden = true;
        return;
    }

    const tile = document.querySelector('main.tile');
    if (!tile) {
        if (container) container.hidden = true;
        return;
    }

    if (!container) {
        container = document.createElement('div');
        container.id = 'mcpay-sponsored-checkout-links';
        container.className = 'd-flex flex-wrap flex-column gap-1 text-center';
        tile.insertAdjacentElement('afterend', container);
    } else if (container.previousElementSibling !== tile) {
        tile.insertAdjacentElement('afterend', container);
    }

    container.hidden = false;
    container.replaceChildren(...matches.map(({ link }) => {
        const anchor = document.createElement('a');
        anchor.href = link.url;
        anchor.target = '_blank';
        anchor.rel = 'noopener noreferrer sponsored';
        anchor.textContent = link.title;
        anchor.setAttribute('style', link.style);
        return anchor;
    }));
}
// MCPL-AD-COMPONENT-END

function waitForCheckout() {
    const getCheckout = () => document.getElementById('Checkout')?.__vue__;
    const existing = getCheckout();
    if (existing) return Promise.resolve(existing);

    return new Promise((resolve, reject) => {
        let attempts = 0;
        const check = () => {
            const checkout = getCheckout();
            if (checkout) {
                resolve(checkout);
            } else if (attempts >= 99) {
                reject(new Error('Could not connect the MultiChainPayments asset picker to checkout.'));
            } else {
                attempts++;
                window.setTimeout(check, 100);
            }
        };
        window.setTimeout(check, 0);
    });
}

function connectPicker(checkout) {
    const selector = 'asset-picker[data-mcpay-picker]';
    const root = document.getElementById('Checkout') || document.body;
    const initializedPickers = new WeakSet();

    return new Promise((resolve, reject) => {
        const initializeCurrentPicker = () => {
            const picker = document.querySelector(selector);
            if (!picker?.isConnected || initializedPickers.has(picker)) return;

            initializedPickers.add(picker);
            picker.chains = chains;

            const selectedPaymentMethodId = picker.dataset.selectedPaymentMethodId;
            const selectedChain = chains.find(chain =>
                chain.coins.some(coin => coin.id === selectedPaymentMethodId));
            if (selectedChain) {
                picker.selectedChainId = selectedChain.id;
                picker.selectedCoin = selectedChain.coins.find(coin =>
                    coin.id === selectedPaymentMethodId);
            }
            // MCPL-AD-COMPONENT-BEGIN
            updateSponsoredLinks(picker, picker.selectedCoin);
            // MCPL-AD-COMPONENT-END

            picker.addEventListener('asset-change', event => {
                // MCPL-AD-COMPONENT-BEGIN
                updateSponsoredLinks(picker, event.detail?.coin);
                // MCPL-AD-COMPONENT-END
                checkout.changePaymentMethod(event.detail.coin.id);
            });

            window.clearTimeout(timeoutId);
            resolve(picker);
        };

        const observer = new MutationObserver(initializeCurrentPicker);
        const timeoutId = window.setTimeout(() => {
            observer.disconnect();
            reject(new Error('MultiChainPayments asset picker element was not rendered.'));
        }, 10000);
        observer.observe(root, { childList: true, subtree: true });
        initializeCurrentPicker();
    });
}

waitForCheckout().then(connectPicker);
