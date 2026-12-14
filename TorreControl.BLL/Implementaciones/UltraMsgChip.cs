using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using Newtonsoft.Json.Linq;

namespace TorreControl.BLL
{
    /// <summary>
    /// Resultado de consultar el estado de una instancia de UltraMsg antes de enviar un WhatsApp
    /// </summary>
    public enum EstadoInstanciaWhatsapp
    {
        /// <summary>La sesión de WhatsApp está autenticada: el envío debería salir</summary>
        Disponible = 0,

        /// <summary>UltraMsg respondió y la sesión NO está autenticada (cerrada, pidiendo QR, en espera, etc.)</summary>
        NoDisponible = 1,

        /// <summary>No se pudo determinar (UltraMsg no respondió, timeout o respuesta ilegible): se envía igual, como antes</summary>
        Desconocido = 2
    }

    /// <summary>
    /// Consulta el estado de una instancia de UltraMsg (endpoint instance/status) para saber si la sesión de
    /// WhatsApp del chip está abierta antes de enviar. Falla "abierta": si no se puede consultar devuelve
    /// Desconocido y el llamador debe enviar igual, para no perder alertas por una caída del chequeo.
    /// El resultado se guarda en memoria unos segundos para no consultar en cada mensaje de una ráfaga.
    /// </summary>
    public static class UltraMsgChip
    {
        #region Atributos

        private const int SegundosCache = 60;
        private const int TimeoutMilisegundos = 5000;

        private static readonly object candado = new object();
        private static readonly Dictionary<string, ResultadoCache> cache = new Dictionary<string, ResultadoCache>();

        private class ResultadoCache
        {
            public DateTime Fecha;
            public EstadoInstanciaWhatsapp Estado;
            public string Detalle;
        }

        #endregion

        #region Métodos públicos

        /// <summary>
        /// Indica si la sesión de la instancia está abierta (status "authenticated" en UltraMsg).
        /// Usa un resultado en memoria de hasta 60 segundos para la misma instancia.
        /// </summary>
        /// <param name="instancia">Instancia de UltraMsg (p.ej. instance196600)</param>
        /// <param name="token">Token de la instancia (viene de appSettings; nunca se escribe en detalle ni en logs)</param>
        /// <param name="detalle">Estado devuelto por UltraMsg o motivo por el que no se pudo consultar (sin token ni URL)</param>
        /// <returns>Disponible, NoDisponible o Desconocido (en este último caso conviene enviar igual)</returns>
        public static EstadoInstanciaWhatsapp ObtenerEstado(string instancia, string token, out string detalle)
        {
            lock (candado)
            {
                ResultadoCache guardado;
                if (cache.TryGetValue(instancia, out guardado) && (DateTime.Now - guardado.Fecha).TotalSeconds < SegundosCache)
                {
                    detalle = guardado.Detalle;
                    return guardado.Estado;
                }
            }

            var estado = Consultar(instancia, token, out detalle);

            lock (candado)
            {
                cache[instancia] = new ResultadoCache { Fecha = DateTime.Now, Estado = estado, Detalle = detalle };
            }

            return estado;
        }

        #endregion

        #region Métodos privados

        /// <summary>
        /// Llama a https://api.ultramsg.com/{instancia}/instance/status y clasifica la respuesta
        /// </summary>
        /// <param name="instancia">Instancia de UltraMsg</param>
        /// <param name="token">Token de la instancia</param>
        /// <param name="detalle">Estado leído (status + substatus) o motivo de falla, sin token</param>
        /// <returns>Estado de la instancia; Desconocido ante cualquier falla de la consulta</returns>
        private static EstadoInstanciaWhatsapp Consultar(string instancia, string token, out string detalle)
        {
            detalle = string.Empty;

            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

                var url = "https://api.ultramsg.com/" + instancia + "/instance/status?token=" + Uri.EscapeDataString(token);
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "GET";
                request.Timeout = TimeoutMilisegundos;
                request.ReadWriteTimeout = TimeoutMilisegundos;

                string respuesta;
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    respuesta = reader.ReadToEnd();
                }

                var cuenta = JObject.Parse(respuesta)["status"];
                var acc = cuenta == null ? null : cuenta["accountStatus"];
                var st = acc == null ? string.Empty : Convert.ToString(acc["status"]);
                var sub = acc == null ? string.Empty : Convert.ToString(acc["substatus"]);

                detalle = (st + " " + sub).Trim();

                if (detalle == string.Empty)
                {
                    // Respuesta sin el estado esperado: no se puede asegurar nada, se trata como desconocido
                    detalle = "respuesta sin estado";
                    return EstadoInstanciaWhatsapp.Desconocido;
                }

                return string.Equals(st, "authenticated", StringComparison.OrdinalIgnoreCase)
                    ? EstadoInstanciaWhatsapp.Disponible
                    : EstadoInstanciaWhatsapp.NoDisponible;
            }
            catch (Exception ex)
            {
                // Nunca incluir la URL (lleva el token); solo el mensaje, con el token enmascarado por si acaso
                var mensaje = ex.Message ?? string.Empty;
                if (!string.IsNullOrEmpty(token))
                    mensaje = mensaje.Replace(token, "***");

                detalle = "no se pudo consultar (" + mensaje + ")";
                return EstadoInstanciaWhatsapp.Desconocido;
            }
        }

        #endregion
    }
}
