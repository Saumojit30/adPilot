import DOMPurify from 'dompurify'
import { marked } from 'marked'

// Safe report rendering (T14 design §7, decision 3): report markdown
// is LLM-authored and embeds tenant-controlled strings (campaign
// names), so it is an XSS surface. Pipeline: marked (pinned) →
// DOMPurify (pinned) with a tight allowlist → v-html on the
// sanitized output only. [tc:N] citations are linkified AFTER
// sanitization by walking text nodes — never by string-replacing
// into HTML. Figures are opaque text: nothing here parses or
// reformats numbers.

const ALLOWED_TAGS = [
  'h1', 'h2', 'h3', 'h4', 'h5', 'h6',
  'p', 'br', 'hr', 'blockquote',
  'ul', 'ol', 'li',
  'strong', 'em', 'del', 'code', 'pre',
  'table', 'thead', 'tbody', 'tr', 'th', 'td',
  'a',
]

const ALLOWED_ATTR = ['href', 'title']

/** Render markdown to sanitized HTML safe for v-html. */
export function renderReportMarkdown(markdown: string): string {
  const html = marked.parse(markdown, { async: false }) as string
  const clean = DOMPurify.sanitize(html, {
    ALLOWED_TAGS,
    ALLOWED_ATTR,
    // No raw HTML passthrough, no images, no data:/javascript: URLs.
    ALLOWED_URI_REGEXP: /^(?:https?:|mailto:|#|\/)/i,
  })
  return linkifyCitations(clean)
}

const CITATION_RE = /\[tc:(\d+)\]/g

/**
 * Wrap [tc:N] citations in anchor links to the citations list by
 * walking text nodes of the sanitized DOM. Code/pre content is
 * left untouched so quoted citations stay literal.
 */
export function linkifyCitations(html: string): string {
  const doc = new DOMParser().parseFromString(html, 'text/html')
  const walker = doc.createTreeWalker(doc.body, NodeFilter.SHOW_TEXT)
  const textNodes: Text[] = []
  let node: Node | null
  while ((node = walker.nextNode()) !== null) {
    const parent = (node as Text).parentElement
    if (parent && parent.closest('code, pre, a')) continue
    if (CITATION_RE.test(node.textContent ?? '')) {
      textNodes.push(node as Text)
    }
    CITATION_RE.lastIndex = 0
  }

  for (const textNode of textNodes) {
    const text = textNode.textContent ?? ''
    const fragment = doc.createDocumentFragment()
    let lastIndex = 0
    for (const match of text.matchAll(CITATION_RE)) {
      const index = match.index ?? 0
      if (index > lastIndex) {
        fragment.appendChild(doc.createTextNode(text.slice(lastIndex, index)))
      }
      const anchor = doc.createElement('a')
      anchor.href = `#citation-${match[1]}`
      anchor.className = 'citation-link'
      anchor.textContent = match[0]
      fragment.appendChild(anchor)
      lastIndex = index + match[0].length
    }
    if (lastIndex < text.length) {
      fragment.appendChild(doc.createTextNode(text.slice(lastIndex)))
    }
    textNode.replaceWith(fragment)
  }

  // External links: noopener, and only http/https/mailto survived
  // sanitization above.
  for (const anchor of doc.querySelectorAll('a[href]')) {
    const href = anchor.getAttribute('href') ?? ''
    if (/^https?:/i.test(href)) {
      anchor.setAttribute('rel', 'noopener noreferrer')
      anchor.setAttribute('target', '_blank')
    }
  }

  return doc.body.innerHTML
}
