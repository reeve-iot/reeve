;(function () {
  try {
    const mode = localStorage.getItem('mui-mode') || 'light'
    const scheme =
      mode === 'system'
        ? matchMedia('(prefers-color-scheme: dark)').matches
          ? localStorage.getItem('mui-color-scheme-dark') || 'dark'
          : localStorage.getItem('mui-color-scheme-light') || 'light'
        : mode === 'light'
          ? localStorage.getItem('mui-color-scheme-light') || 'light'
          : localStorage.getItem('mui-color-scheme-dark') || 'dark'
    document.documentElement.dataset.theme = scheme
  } catch {
    document.documentElement.dataset.theme = 'light'
  }
})()
