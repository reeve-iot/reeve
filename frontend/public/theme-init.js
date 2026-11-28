;(function () {
  try {
    var mode = localStorage.getItem('mui-mode') || 'light'
    var scheme =
      mode === 'system'
        ? matchMedia('(prefers-color-scheme: dark)').matches
          ? localStorage.getItem('mui-color-scheme-dark') || 'dark'
          : localStorage.getItem('mui-color-scheme-light') || 'light'
        : mode === 'light'
          ? localStorage.getItem('mui-color-scheme-light') || 'light'
          : localStorage.getItem('mui-color-scheme-dark') || 'dark'
    document.documentElement.setAttribute('data-theme', scheme)
  } catch (e) {
    document.documentElement.setAttribute('data-theme', 'light')
  }
})()
