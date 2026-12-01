// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { centeredScrollTop, isFullyVisibleInContainer, revealInScrollContainer } from './scroll-container'

const containerGeometry = {
  clientHeight: 748,
  clientTop: 0,
  scrollHeight: 4000,
  scrollTop: 1883,
}

describe('scroll container geometry', () => {
  afterEach(() => {
    document.body.innerHTML = ''
    vi.restoreAllMocks()
  })

  it('centers a clipped target inside the real scroll container', () => {
    const next = centeredScrollTop(
      containerGeometry,
      { top: 56 },
      { top: 682.671875, height: 256 },
    )
    expect(next).toBeCloseTo(2263.671875, 4)
  })

  it('clamps the centered position to the container max scroll', () => {
    const next = centeredScrollTop(
      { ...containerGeometry, scrollHeight: 2300 },
      { top: 56 },
      { top: 682.671875, height: 256 },
    )
    expect(next).toBe(1552)
  })

  it('keeps the top edge readable when the target is taller than the viewport', () => {
    const next = centeredScrollTop(
      containerGeometry,
      { top: 0 },
      { top: 900, height: 1000 },
    )
    expect(next).toBe(1883 + 900 - 8)
  })

  it('requires the whole target to sit inside the container margin', () => {
    expect(isFullyVisibleInContainer(
      { clientHeight: 800, clientTop: 0 },
      { top: 0 },
      { top: 100, height: 256 },
    )).toBe(true)
    expect(isFullyVisibleInContainer(
      { clientHeight: 800, clientTop: 0 },
      { top: 0 },
      { top: 2, height: 256 },
    )).toBe(false)
    expect(isFullyVisibleInContainer(
      { clientHeight: 800, clientTop: 0 },
      { top: 0 },
      { top: 680.671875, height: 256 },
    )).toBe(false)
  })

  it('moves the app scroller instead of the window', () => {
    const scroller = document.createElement('div')
    scroller.style.overflowY = 'auto'
    vi.spyOn(window, 'getComputedStyle').mockReturnValue({ overflowY: 'auto' } as CSSStyleDeclaration)
    Object.defineProperties(scroller, {
      clientHeight: { configurable: true, value: 748 },
      scrollHeight: { configurable: true, value: 4000 },
      scrollTop: { configurable: true, writable: true, value: 1883 },
    })
    vi.spyOn(scroller, 'getBoundingClientRect').mockReturnValue({
      top: 56,
      bottom: 804,
      left: 0,
      right: 390,
      width: 390,
      height: 748,
      x: 0,
      y: 56,
      toJSON: () => ({}),
    } as DOMRect)
    const target = document.createElement('textarea')
    vi.spyOn(target, 'getBoundingClientRect').mockReturnValue({
      top: 682.671875,
      bottom: 938.671875,
      left: 50,
      right: 340,
      width: 290,
      height: 256,
      x: 50,
      y: 682.671875,
      toJSON: () => ({}),
    } as DOMRect)
    scroller.append(target)
    document.body.append(scroller)
    const scrollIntoView = vi.fn()
    Element.prototype.scrollIntoView = scrollIntoView

    expect(revealInScrollContainer(target)).toBe(true)
    expect(scroller.scrollTop).toBeCloseTo(2263.671875, 4)
    expect(scrollIntoView).not.toHaveBeenCalled()
  })

  it('leaves an already visible target untouched', () => {
    const scroller = document.createElement('div')
    scroller.style.overflowY = 'auto'
    vi.spyOn(window, 'getComputedStyle').mockReturnValue({ overflowY: 'auto' } as CSSStyleDeclaration)
    Object.defineProperties(scroller, {
      clientHeight: { configurable: true, value: 748 },
      scrollHeight: { configurable: true, value: 3000 },
      scrollTop: { configurable: true, writable: true, value: 500 },
    })
    vi.spyOn(scroller, 'getBoundingClientRect').mockReturnValue({
      top: 56,
      bottom: 804,
      left: 0,
      right: 390,
      width: 390,
      height: 748,
      x: 0,
      y: 56,
      toJSON: () => ({}),
    } as DOMRect)
    const target = document.createElement('textarea')
    vi.spyOn(target, 'getBoundingClientRect').mockReturnValue({
      top: 300,
      bottom: 556,
      left: 50,
      right: 340,
      width: 290,
      height: 256,
      x: 50,
      y: 300,
      toJSON: () => ({}),
    } as DOMRect)
    scroller.append(target)
    document.body.append(scroller)

    expect(revealInScrollContainer(target)).toBe(false)
    expect(scroller.scrollTop).toBe(500)
  })
})
