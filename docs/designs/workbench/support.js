// The repo's stand-in for the claude.ai design canvas's runtime, so the owner's workbench mockups (*.dc.html) open from a
// checkout in any browser. It is ours, not the canvas's: never upload it to the canvas, which supplies its own support.js
// under this name and is what the mockups are drawn on. It knows what these mockups use and nothing more (README.md,
// "Opening a mockup from the repo"):
//
//   <x-dc> holding <helmet> (what goes into <head>) and the screen;
//   <sc-for list="{{path}}" as="name"> and <sc-if value="{{path}}">;
//   {{path}} in text and in attributes: a dotted path into what the component's renderVals() returns or a loop's name,
//     or true, false, null, a number or a quoted string;
//   an on* attribute bound to a function (onClick="{{pick}}"); an attribute bound to false, null or nothing is left out;
//   the component, <script type="text/x-dc" data-dc-script data-props='...'>class Component extends DCLogic {...}</script>,
//     with props, state, setState(patch) and renderVals().
//
// A tag or a binding it does not know is named once in the console and drawn as well as it can be, so a new construct
// drawn on the canvas shows up as a warning here instead of a silently different screen.
(function () {
  'use strict';

  // The rest of the page, as text. The browser's parser moves a loop that sits inside a <tbody> out of the table (foster
  // parenting), so the screen cannot be read back from the page the browser built: it is read from the source instead.
  // A file:// page cannot fetch itself, and <plaintext> makes the parser hand over everything after it as one text node,
  // parsing and running none of it.
  document.write('<plaintext id="dc-source" style="display:none">');

  class DCLogic {
    constructor(props) {
      this.props = props || {};
      this.state = {};
    }

    setState(patch) {
      const next = typeof patch === 'function' ? patch(this.state, this.props) : patch;
      this.state = Object.assign({}, this.state, next);
      if (this.dcDraw) {
        this.dcDraw();
      }
    }

    renderVals() {
      return {};
    }
  }
  window.DCLogic = DCLogic;

  const told = new Set();
  function tell(what) {
    if (!told.has(what)) {
      told.add(what);
      console.warn('support.js (the repo stand-in, not the canvas): ' + what);
    }
  }

  const ONE = /^\{\{([^}]*)\}\}$/;
  const ANY = /\{\{([^}]*)\}\}/g;
  const PATH = /^[A-Za-z_$][\w$]*(\.(?:[A-Za-z_$][\w$]*|\d+))*$/;

  // A binding's value: a literal, or a path looked up from the innermost scope out (a loop's name, then renderVals(), then
  // the component itself).
  function valueOf(expr, scopes) {
    const e = expr.trim();
    if (e === 'true') {
      return true;
    }
    if (e === 'false') {
      return false;
    }
    if (e === 'null' || e === 'undefined' || e === '') {
      return null;
    }
    if (/^-?\d+(\.\d+)?$/.test(e)) {
      return Number(e);
    }
    if (/^'[^']*'$|^"[^"]*"$/.test(e)) {
      return e.slice(1, -1);
    }
    if (!PATH.test(e)) {
      tell('a binding it cannot read, drawn empty: {{' + e + '}}');
      return null;
    }
    const parts = e.split('.');
    const scope = scopes.find((s) => s !== null && typeof s === 'object' && parts[0] in s);
    if (!scope) {
      return null;
    }
    let v = scope[parts[0]];
    for (const key of parts.slice(1)) {
      if (v === null || v === undefined) {
        return null;
      }
      v = v[key];
    }
    return v === undefined ? null : v;
  }

  function interpolate(text, scopes) {
    return text.replace(ANY, (_, e) => {
      const v = valueOf(e, scopes);
      return v === null ? '' : String(v);
    });
  }

  // The value of an sc- tag's attribute, which is one binding.
  function bound(node, name, scopes) {
    const raw = node.getAttribute(name);
    if (raw === null) {
      return null;
    }
    const one = ONE.exec(raw.trim());
    return one ? valueOf(one[1], scopes) : raw;
  }

  // The nodes one node of the screen draws as: none, one, or (for a loop) many.
  function draw(node, scopes, component) {
    if (node.nodeType === Node.TEXT_NODE) {
      return [document.createTextNode(interpolate(node.nodeValue, scopes))];
    }
    if (node.nodeType !== Node.ELEMENT_NODE) {
      return [];
    }
    const children = (inner) => Array.from(node.childNodes).flatMap((child) => draw(child, inner, component));
    if (node.localName === 'template' && node.hasAttribute('data-sc')) {
      const kind = node.getAttribute('data-sc');
      const inside = (inner) => Array.from(node.content.childNodes).flatMap((child) => draw(child, inner, component));
      if (kind === 'for') {
        const list = bound(node, 'list', scopes);
        const name = node.getAttribute('as') || 'item';
        const items = Array.isArray(list) ? list : list && typeof list[Symbol.iterator] === 'function' ? Array.from(list) : [];
        return items.flatMap((item) => inside([{ [name]: item }, ...scopes]));
      }
      if (kind === 'if') {
        const v = bound(node, 'value', scopes);
        if (v === null) {
          tell('an <sc-if> whose value names nothing, drawn as false (a misspelt key?): ' + node.getAttribute('value'));
        }
        return v ? inside(scopes) : [];
      }
      tell('a tag it does not know, its content drawn as it stands: <sc-' + kind + '>');
      return inside(scopes);
    }
    const el = node.cloneNode(false);
    for (const { name, value: raw } of Array.from(node.attributes)) {
      if (!raw.includes('{{')) {
        continue;
      }
      el.removeAttribute(name);
      const one = ONE.exec(raw.trim());
      if (!one) {
        el.setAttribute(name, interpolate(raw, scopes));
        continue;
      }
      const v = valueOf(one[1], scopes);
      if (/^on/i.test(name)) {
        if (typeof v === 'function') {
          el.addEventListener(name.slice(2).toLowerCase(), (event) => v.call(component, event));
        } else if (v !== null) {
          tell('an event bound to something that is not a function: ' + name + '="' + raw + '"');
        }
        continue;
      }
      if (v === null || v === false) {
        continue;
      }
      el.setAttribute(name, v === true ? '' : String(v));
    }
    el.append(...children(scopes));
    return [el];
  }

  // Parses markup into a fragment the page does not run: a <template>'s content.
  function parse(markup) {
    const t = document.createElement('template');
    t.innerHTML = markup;
    return t.content;
  }

  function start() {
    const holder = document.getElementById('dc-source');
    if (!holder) {
      return;
    }
    const source = holder.textContent;
    holder.remove();

    // Whatever the head still held after this script, then the <helmet>, go into <head>.
    const restOfHead = /^([\s\S]*?)<\/head>/i.exec(source);
    if (restOfHead) {
      document.head.append(...Array.from(parse(restOfHead[1]).childNodes));
    }
    const dc = /<x-dc>([\s\S]*)<\/x-dc>/i.exec(source);
    if (!dc) {
      tell('no <x-dc> in the page, nothing to draw');
      return;
    }
    let screenMarkup = dc[1];
    const helmet = /<helmet>([\s\S]*?)<\/helmet>/i.exec(screenMarkup);
    if (helmet) {
      document.head.append(...Array.from(parse(helmet[1]).childNodes));
      screenMarkup = screenMarkup.replace(helmet[0], '');
    }
    // An sc- tag becomes a <template>, which a table may hold anywhere, so the parser leaves a loop of rows where it is.
    const screen = parse(screenMarkup.replace(/<sc-([a-z-]+)\b/gi, '<template data-sc="$1"').replace(/<\/sc-[a-z-]+\s*>/gi, '</template>'));

    let Component = null;
    let props = {};
    const tag = /<script\b[^>]*\bdata-dc-script\b[^>]*>/i.exec(source);
    if (tag) {
      const opened = parse(tag[0] + '</script>').firstElementChild;
      const propsText = opened && opened.getAttribute('data-props');
      if (propsText) {
        try {
          props = JSON.parse(propsText);
        } catch (error) {
          tell('data-props is not JSON: ' + error.message);
        }
      }
      const code = source.slice(tag.index + tag[0].length).split(/<\/script>/i)[0];
      try {
        Component = new Function('DCLogic', code + '\n;return typeof Component === "function" ? Component : null;')(DCLogic);
      } catch (error) {
        console.error(error);
        tell('the component script did not run: ' + error.message);
      }
    }

    const root = document.createElement('div');
    root.id = 'dc-root';
    document.body.append(root);

    // A mockup reads states from the address's #hash in its constructor (Main's #running, #opening, #grading), so a new
    // hash makes a new component.
    function mount() {
      const component = Component ? new Component(props) : null;
      const drawAll = () => {
        let vals = {};
        try {
          vals = (component && component.renderVals()) || {};
        } catch (error) {
          console.error(error);
          tell('renderVals() threw: ' + error.message);
        }
        const scopes = component ? [vals, component] : [vals];
        root.replaceChildren(...Array.from(screen.childNodes).flatMap((node) => draw(node, scopes, component)));
      };
      if (component) {
        component.dcDraw = drawAll;
      }
      drawAll();
      document.documentElement.setAttribute('data-dc-drawn', '');
    }
    window.addEventListener('hashchange', mount);
    mount();
  }

  document.addEventListener('DOMContentLoaded', start);
})();
