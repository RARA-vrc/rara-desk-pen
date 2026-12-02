// copy button for the repository URL (this file is required by package-list-action)
document.getElementById('copy').addEventListener('click', function () {
  var b = this;
  navigator.clipboard.writeText(document.getElementById('repo').textContent).then(function () { b.textContent = 'コピーしました'; });
});
