/**
 * The app shell scrolls inside <main>, not the window. Search-target locating
 * and refresh anchoring must use that real container instead of scrollIntoView
 * on the document, which would measure against the wrong viewport and ignore
 * panels that are still growing above the target.
 */

export function findScrollContainer(element: HTMLElement | null): HTMLElement | null {
  let node = element?.parentElement ?? null
  while (node) {
    const style = window.getComputedStyle(node)
    if (/(auto|scroll)/.test(style.overflowY)) {
      return node
    }
    node = node.parentElement
  }
  return null
}

/**
 * Return the container scrollTop that puts the element in the middle of the
 * container's visible box. The element height must fit; otherwise align its
 * top with a small margin so at least the beginning remains readable.
 */
export function centeredScrollTop(
  container: Pick<HTMLElement, 'clientHeight' | 'clientTop' | 'scrollHeight' | 'scrollTop'>,
  containerRect: Pick<DOMRect, 'top'>,
  elementRect: Pick<DOMRect, 'top' | 'height'>,
  margin = 8,
): number {
  const viewTop = containerRect.top + container.clientTop
  const fits = elementRect.height + margin * 2 <= container.clientHeight
  const targetTop = fits
    ? viewTop + (container.clientHeight - elementRect.height) / 2
    : viewTop + margin
  const maxScrollTop = Math.max(0, container.scrollHeight - container.clientHeight)
  return Math.max(0, Math.min(maxScrollTop, container.scrollTop + elementRect.top - targetTop))
}

export function isFullyVisibleInContainer(
  container: Pick<HTMLElement, 'clientHeight' | 'clientTop'>,
  containerRect: Pick<DOMRect, 'top'>,
  elementRect: Pick<DOMRect, 'top' | 'height'>,
  margin = 8,
): boolean {
  const viewTop = containerRect.top + container.clientTop
  const viewBottom = viewTop + container.clientHeight
  return elementRect.height > 0
    && elementRect.top >= viewTop + margin
    && elementRect.top + elementRect.height <= viewBottom - margin
}

/**
 * Bring an element into the app scroll container without touching window
 * scroll or any intermediate scroll parent. Returns true when it moved.
 */
export function revealInScrollContainer(element: HTMLElement, margin = 8): boolean {
  if (typeof window === 'undefined' || !element.isConnected) return false
  const container = findScrollContainer(element)
  if (!container) {
    element.scrollIntoView?.({ block: 'center', behavior: 'auto' })
    return false
  }
  const containerRect = container.getBoundingClientRect()
  const elementRect = element.getBoundingClientRect()
  if (isFullyVisibleInContainer(container, containerRect, elementRect, margin)) return false
  const next = centeredScrollTop(container, containerRect, elementRect, margin)
  if (Math.abs(next - container.scrollTop) < 1) return false
  container.scrollTop = next
  return true
}
