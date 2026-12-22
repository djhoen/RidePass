// Finix.js loader. Finix requires the library to be served from js.finix.com (bundling or
// self-hosting it breaks PCI scope), so it is injected as a script tag on first use only.

const FINIX_JS_URL = 'https://js.finix.com/v/2/finix.js'
const LOAD_ERROR = 'The card form could not be loaded. Check your connection and try again.'

let finixPromise: Promise<any> | null = null

/** Resolves window.Finix, injecting the script once. A failed load is retried on the next call. */
export function loadFinix(): Promise<any> {
    const existing = (window as any).Finix
    if (existing) return Promise.resolve(existing)
    if (finixPromise) return finixPromise

    finixPromise = new Promise<any>((resolve, reject) => {
        const fail = () => {
            finixPromise = null
            script.remove()
            reject(new Error(LOAD_ERROR))
        }
        const script = document.createElement('script')
        script.src = FINIX_JS_URL
        script.async = true
        script.onload = () => {
            const finix = (window as any).Finix
            if (finix) resolve(finix)
            else fail()
        }
        script.onerror = fail
        document.head.appendChild(script)
    })
    return finixPromise
}
