using System;

namespace TorreControl.DAL
{
    public interface ISpWtspSendMessageDAL : IDisposable
    {
        /// <summary>
        /// Envía un mensaje de WhatsApp (SP SpWtspSendMessage). Devuelve la respuesta del SP (columna RESPUESTA) o null si no devuelve filas
        /// </summary>
        string EnviarMensajeWhatsapp(string grupoId, string body);

        /// <summary>
        /// Envía un mensaje de WhatsApp indicando instancia y token (SP SpWtspSendMessageEx).
        /// Devuelve la respuesta del SP (columna RESPUESTA) o null si no devuelve filas
        /// </summary>
        string EnviarMensajeWhatsappEx(string instancia, string token, string grupoId, string body);
    }
}
