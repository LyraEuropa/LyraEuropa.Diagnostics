// SPDX-License-Identifier: EUPL-1.2
// Runs the page serializer of the remote assistance browser script (src/LyraEuropa.Diagnostics/RemoteAssistance/
// client.js, the part between its "// <serializer>" and "// </serializer>" markers, read from the file as it ships)
// over a small hand-built tree of element and text objects shaped like the DOM nodes it reads (nodeType, tagName,
// attributes, childNodes, value, checked): the real function, on stand-ins for a browser's nodes. Checks that the
// sensitive values never leave the browser and that the flat list keeps every parent before its children.
// No dependency: Node.js 18 or later.
//
//   node tests/remote-assistance-serializer.mjs
//
// Prints one line per failing check and a summary line; exits with 1 when a check fails or the script cannot be read.

import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import vm from 'node:vm';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const script = readFileSync(join(root, 'src/LyraEuropa.Diagnostics/RemoteAssistance/client.js'), 'utf8');
const part = script.match(/\/\/ <serializer>[^\n]*\n([\s\S]*?)\n\s*\/\/ <\/serializer>/);
if (!part) {
    console.error('The browser script has no serializer part.');
    process.exit(1);
}

const context = vm.createContext({ URL });
vm.runInContext(`${part[1]}\nglobalThis.serializeNodes = serializeNodes; globalThis.MASK = MASK;
globalThis.pageAddress = typeof pageAddress === 'function' ? pageAddress : undefined;`, context);

function element(tag, attributes = {}, children = [], properties = {}) {
    return {
        nodeType: 1,
        tagName: tag.toUpperCase(),
        id: attributes.id || '',
        attributes: Object.entries(attributes).map(([name, value]) => ({ name, value })),
        hasAttribute: name => Object.hasOwn(attributes, name),
        getAttribute: name => (Object.hasOwn(attributes, name) ? attributes[name] : null),
        childNodes: children,
        ...properties,
    };
}

function text(value) {
    return { nodeType: 3, nodeValue: value };
}

const page = element('body', { class: 'app' }, [
    element('h1', {}, [text('Checkout')]),
    element('input', { type: 'password', value: 'attribute-secret' }, [], { type: 'password', value: 'hunter2' }),
    element('input', { type: 'hidden', name: '__RequestVerificationToken' }, [], { type: 'hidden', value: 'CfDJ8-token' }),
    element('input', { type: 'text', autocomplete: 'one-time-code' }, [], { type: 'text', value: '424242' }),
    element('input', { type: 'text', name: 'city' }, [], { type: 'text', value: 'Brussels' }),
    ...['cc-name', 'cc-given-name', 'cc-additional-name', 'cc-family-name', 'cc-number', 'cc-exp', 'cc-exp-month',
        'cc-exp-year', 'cc-csc', 'cc-type', 'current-password', 'new-password', 'one-time-code'].map(token =>
        element('input', { type: 'text', autocomplete: `billing ${token}`, class: `token-${token}` }, [], { type: 'text', value: `typed-${token}` })),
    element('input', { type: 'text', autocomplete: 'billing\tcc-number', class: 'token-tab' }, [], { type: 'text', value: 'SECRET-tab' }),
    element('input', { type: 'checkbox' }, [], { type: 'checkbox', checked: true }),
    element('section', { 'data-lyra-sensitive': '' }, [
        element('p', {}, [text('IBAN FR76 3000')]),
        element('input', { type: 'text' }, [], { type: 'text', value: 'card-holder' }),
        element('textarea', {}, [text('ignored child')], { value: 'private note' }),
        element('div', { class: 'card', title: 'title-FR76', 'aria-label': 'label-FR76', 'data-account': 'acct-789', role: 'group' }, [
            element('img', { src: '/avatar?token=tok-123', alt: 'alt-secret', class: 'pic' }),
            element('a', { href: '/reset?token=tok-456', id: 'reset' }, [text('Reset')]),
            element('input', { type: 'checkbox', 'aria-valuetext': 'valuetext-secret' }, [], { type: 'checkbox', checked: true }),
            element('input', { type: 'text', placeholder: 'placeholder-secret' }, [], { type: 'text', value: '' }),
            element('select', { style: 'width:10em' }, [
                element('option', { value: 'opt-secret' }, [text('Option label')], { selected: true }),
            ]),
        ]),
        element('div', { class: 'styled', style: 'color:red;background:URL(https://app.example/a?t=tok-style);background-image:image-set(\'tok-set.png\' 1x);--x:\\75rl(tok-escape);width:2em' }),
    ]),
    element('select', { autocomplete: 'cc-exp-month', name: 'card-month', class: 'month' }, [
        element('option', { value: '01', label: 'label-01' }, [text('exp-01')], { selected: false }),
        element('option', { value: '07' }, [text('exp-07')], { selected: true }),
    ], { type: 'select-one', value: '07' }),
    element('input', { type: 'radio', autocomplete: 'cc-type', 'aria-label': 'radio-visa', class: 'card-type' }, [], { type: 'radio', checked: true }),
    element('input', { type: 'checkbox', autocomplete: 'billing cc-name', class: 'card-name' }, [], { type: 'checkbox', checked: true }),
    element('select', { name: 'brand' }, [
        element('option', { autocomplete: 'cc-type', label: 'label-brand' }, [text('option-brand')], { selected: true }),
    ], { type: 'select-one' }),
    element('select', { name: 'country' }, [
        element('option', {}, [text('Belgium')], { selected: true }),
    ], { type: 'select-one' }),
    element('div', { class: 'public', style: 'background:url(/public.png)' }),
    element('svg', {}, [
        element('a', { href: '#top' }, [
            element('animate', { attributeName: 'href', values: 'javascript:alert(1)' }),
            element('set', { attributeName: 'href', to: 'javascript:alert(2)' }),
            element('animateMotion', { from: 'javascript:alert(3)' }),
            element('animateTransform', { to: 'javascript:alert(4)' }),
            text('kept'),
        ]),
    ]),
    element('script', {}, [text('steal()')]),
    element('div', { id: 'lyra-remote-assistance-banner' }, [text('banner')]),
    element('a', { href: '/orders/7', onclick: 'steal()' }, [text('Order')]),
    { nodeType: 8, nodeValue: 'a comment' },
]);

const nodes = context.serializeNodes(page, 'https://app.example/checkout');
const json = JSON.stringify(nodes);
const mask = context.MASK;
const checks = [
    ['the password typed never leaves', !json.includes('hunter2') && !json.includes('attribute-secret')],
    ['the password field shows the mask', nodes.some(node => node.a && node.a.type === 'password' && node.a.value === mask)],
    ['the hidden field carries no value', !json.includes('CfDJ8') && nodes.some(node => node.a && node.a.type === 'hidden' && !('value' in node.a))],
    ['a one-time-code field is masked', !json.includes('424242')],
    ['every card, password and one-time-code autocomplete token masks its field',
        !json.includes('typed-') && !json.includes('SECRET-tab')
        && nodes.filter(node => node.a && String(node.a.class || '').startsWith('token-')).length === 14
        && nodes.filter(node => node.a && String(node.a.class || '').startsWith('token-')).every(node => node.a.value === mask)],
    ['an ordinary field keeps its value', nodes.some(node => node.a && node.a.name === 'city' && node.a.value === 'Brussels')],
    ['a checked box says so', nodes.some(node => node.a && node.a.type === 'checkbox' && node.a.checked === '')],
    ['a sensitive section masks its texts and values', !json.includes('FR76') && !json.includes('card-holder') && !json.includes('private note')],
    ['a textarea sends its value, not its initial children', !json.includes('ignored child')],
    ['scripts, the banner and comments are left out', !json.includes('steal()') && !json.includes('banner') && !json.includes('comment')],
    ['event handlers are left out', !json.includes('onclick')],
    ['addresses are absolute', nodes.some(node => node.a && node.a.href === 'https://app.example/orders/7')],
    ['the root comes first', nodes[0].t === 'body' && nodes[0].p === -1 && nodes[0].a.class === 'app'],
    ['every parent comes before its children', nodes.every((node, index) => node.p >= -1 && node.p < index)],
    ['texts keep their parent', nodes.some(node => node.x === 'Checkout' && nodes[node.p].t === 'h1')],
    ['a sensitive element keeps no label, address or data attribute',
        ['FR76', 'acct-789', 'tok-123', 'alt-secret', 'tok-456', 'valuetext-secret', 'placeholder-secret', 'opt-secret', 'Option label', 'Reset'].every(secret => !json.includes(secret))],
    ['a sensitive element keeps its presentation attributes',
        nodes.some(node => node.t === 'div' && node.a.class === 'card' && node.a.role === 'group' && Object.keys(node.a).length === 2)
        && nodes.some(node => node.t === 'img' && node.a.class === 'pic' && Object.keys(node.a).length === 1)
        && nodes.some(node => node.t === 'a' && node.a.id === 'reset' && !('href' in node.a))],
    ['a sensitive element tells no checked, selected or empty state',
        nodes.some(node => node.t === 'input' && node.a.type === 'checkbox' && !('checked' in node.a))
        && nodes.some(node => node.t === 'option' && !('selected' in node.a) && !('value' in node.a))
        && nodes.some(node => node.t === 'input' && node.a.type === 'text' && !('placeholder' in node.a) && node.a.value === mask && nodes[node.p].a.class === 'card')],
    ['a card select tells neither its choice nor its option texts',
        ['exp-01', 'exp-07', 'label-01', 'card-month'].every(secret => !json.includes(secret))
        && nodes.some(node => node.t === 'select' && node.a.class === 'month' && Object.keys(node.a).length === 1)
        && nodes.filter(node => node.t === 'option' && nodes[node.p].a.class === 'month').every(node => !('selected' in node.a))],
    ['a card radio, checkbox or option tells no checked or selected state',
        ['radio-visa', 'label-brand', 'option-brand'].every(secret => !json.includes(secret))
        && nodes.some(node => node.t === 'input' && node.a.class === 'card-type' && !('checked' in node.a))
        && nodes.some(node => node.t === 'input' && node.a.class === 'card-name' && !('checked' in node.a))
        && nodes.some(node => node.t === 'option' && nodes[node.p].a.name === 'brand' && !('selected' in node.a))],
    ['an ordinary select still tells its choice',
        nodes.some(node => node.t === 'option' && node.a.selected === '' && nodes[node.p].a.name === 'country')
        && nodes.some(node => node.x === 'Belgium')],
    ['a sensitive element keeps no address in its inline style',
        ['tok-style', 'tok-set', 'tok-escape', 'image-set'].every(secret => !json.includes(secret))
        && nodes.some(node => node.t === 'div' && node.a.class === 'styled' && node.a.style === 'color:red;width:2em')
        && nodes.some(node => node.t === 'div' && node.a.class === 'public' && node.a.style === 'background:url(/public.png)')],
    ['svg animations are left out', !json.includes('javascript') && !nodes.some(node => /^(animate|set|animatemotion|animatetransform)$/.test(node.t || ''))
        && nodes.some(node => node.x === 'kept' && nodes[node.p].t === 'a')],
    ['the page address loses its query, fragment and credentials', typeof context.pageAddress === 'function'
        && context.pageAddress('https://user:pass@app.example:8443/reset/confirm?token=tok-1#access_token=at-2') === 'https://app.example:8443/reset/confirm'
        && context.pageAddress('http://app.example#state=s') === 'http://app.example/'
        && context.pageAddress('not an address') === ''],
];

let failed = 0;
for (const [name, passed] of checks) {
    if (!passed) {
        failed++;
        console.log(`FAIL ${name}`);
    }
}

console.log(`Browser serializer: ${nodes.length} nodes, ${checks.length} checks, ${checks.length - failed} passed, ${failed} failed.`);
process.exit(failed === 0 ? 0 : 1);
