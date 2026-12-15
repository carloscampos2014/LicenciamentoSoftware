// Download de arquivo gerado pela API (ex.: PDF da
// fatura, tarefa 3.5): recebe os bytes em base64 do
// Blazor e dispara o download no navegador, sem link
// público para o arquivo.
window.licenciamentoDownload = {
    base64: function (nomeArquivo, conteudoBase64, contentType) {
        const binario = atob(conteudoBase64);
        const bytes = new Uint8Array(binario.length);
        for (let i = 0; i < binario.length; i++) {
            bytes[i] = binario.charCodeAt(i);
        }
        const blob = new Blob([bytes], { type: contentType });
        const url = URL.createObjectURL(blob);
        const link = document.createElement("a");
        link.href = url;
        link.download = nomeArquivo;
        document.body.appendChild(link);
        link.click();
        link.remove();
        URL.revokeObjectURL(url);
    }
};
