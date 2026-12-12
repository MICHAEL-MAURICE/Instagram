// Small JS surface for things the browser does better than WASM: localStorage, File slicing, Web Crypto, scrolling.
window.ig = {
  storage: {
    get: k => localStorage.getItem(k),
    set: (k, v) => localStorage.setItem(k, v),
    remove: k => localStorage.removeItem(k)
  },
  files: {
    _files: new Map(),
    // Registers the File selected in an <input type=file> and returns a handle plus metadata.
    register: (inputId) => {
      const input = document.getElementById(inputId);
      if (!input || !input.files || input.files.length === 0) return null;
      const f = input.files[0];
      const handle = crypto.randomUUID();
      ig.files._files.set(handle, f);
      return { handle, name: f.name, size: f.size, type: f.type || "application/octet-stream", lastModified: f.lastModified };
    },
    slice: async (handle, start, end) => new Uint8Array(await ig.files._files.get(handle).slice(start, end).arrayBuffer()),
    sha256: async (handle) => {
      const buf = await ig.files._files.get(handle).arrayBuffer();
      const digest = await crypto.subtle.digest("SHA-256", buf);
      return Array.from(new Uint8Array(digest)).map(b => b.toString(16).padStart(2, "0")).join("");
    },
    previewUrl: (handle) => URL.createObjectURL(ig.files._files.get(handle)),
    release: (handle) => ig.files._files.delete(handle)
  },
  // Infinite scroll: calls .NET when the sentinel element becomes visible.
  observe: (elementId, dotnetRef) => {
    const el = document.getElementById(elementId);
    if (!el) return;
    const io = new IntersectionObserver(entries => {
      if (entries.some(e => e.isIntersecting)) dotnetRef.invokeMethodAsync("OnSentinelVisible");
    }, { rootMargin: "600px" });
    io.observe(el);
    el._io = io;
  },
  unobserve: (elementId) => { const el = document.getElementById(elementId); if (el && el._io) el._io.disconnect(); }
};
