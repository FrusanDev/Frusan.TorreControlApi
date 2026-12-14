using System;
using System.Collections.Generic;
using System.Configuration;
using System.Text;
using Newtonsoft.Json;
using TorreControl.BEL;
using TorreControl.DAL;

namespace TorreControl.BLL
{
    public class AlertaBLL : IAlertaBLL
    {
        #region Atributos

        private IAlertaDAL alertaDAL;
        private ISpWtspSendMessageDAL spWtspSendMessageDAL;
        private IRegistroLogEventoErrorDAL registroLogEventoErrorDAL;
        private IEmailSenderDAL emailSenderDAL;

        // Control de frecuencia del log de estado de la instancia del chip 3 (compartido entre requests)
        private static readonly object candadoLogInstanciaChip3 = new object();
        private static string ultimoEstadoLogueadoChip3 = string.Empty;
        private static DateTime ultimoLogEstadoChip3 = DateTime.MinValue;

        // Control de frecuencia del correo de aviso de sesión caída y del log de respuestas del SP de envío
        private static readonly object candadoCorreoInstanciaChip3 = new object();
        private static DateTime ultimoCorreoInstanciaChip3 = DateTime.MinValue;
        private static readonly object candadoLogRespuestaWzap = new object();
        private static readonly Dictionary<string, DateTime> ultimoLogRespuestaWzap = new Dictionary<string, DateTime>();

        #endregion

        #region Constructor

        /// <summary>
        /// Constructor que recibe las dependencias DAL mediante inyección de Unity
        /// </summary>
        /// <param name="alertaDAL"></param>
        /// <param name="spWtspSendMessageDAL"></param>
        /// <param name="registroLogEventoErrorDAL"></param>
        /// <param name="emailSenderDAL"></param>
        public AlertaBLL(IAlertaDAL alertaDAL, ISpWtspSendMessageDAL spWtspSendMessageDAL, IRegistroLogEventoErrorDAL registroLogEventoErrorDAL, IEmailSenderDAL emailSenderDAL)
        {
            this.alertaDAL = alertaDAL;
            this.spWtspSendMessageDAL = spWtspSendMessageDAL;
            this.registroLogEventoErrorDAL = registroLogEventoErrorDAL;
            this.emailSenderDAL = emailSenderDAL;
        }

        #endregion

        #region IAlertaBLL Implementations

        /// <summary>
        /// Valida el tipo de alerta, inserta el evento en la tabla central TC_Evento y dispara la notificación WhatsApp
        /// al grupo Torre de Control y, si corresponde, a los responsables del tipo de alerta
        /// </summary>
        /// <param name="request">DTO con código de tipo de alerta y payload JSON</param>
        /// <param name="origenAutenticado">Código del sistema origen autenticado por API Key; es el único valor de confianza para OrigenSistema</param>
        /// <returns>Id del evento generado en TC_Evento más área/código/severidad, para que el controller difunda la notificación de alerta nueva</returns>
        public AlertaRegistradaBEL IngresarAlerta(IngresarAlertaRequest request, string origenAutenticado)
        {
            var tipoAlerta = this.alertaDAL.ObtenerTipoAlerta(request.CodigoTipoAlerta);
            if (tipoAlerta == null || !tipoAlerta.Activo)
            {
                string mensajeValidacion = $"Tipo de alerta '{request.CodigoTipoAlerta}' no existe o no está activo.";
                RegistrarLogError(origenAutenticado, mensajeValidacion, notificarEmergencia: false);
                throw new Exception(mensajeValidacion);
            }

            try
            {
                string payloadJson = JsonConvert.SerializeObject(request.Payload);

                var evento = new EventoBEL
                {
                    IdTipoAlerta = tipoAlerta.IdTipoAlerta,
                    Payload = payloadJson,
                    Estado = "No atendido",
                    FechaOcurrencia = DateTime.Now,
                    OrigenSistema = origenAutenticado,
                    Severidad = request.Severidad,
                    DescripcionBreve = request.DescripcionBreve,
                    MensajeWhatsapp = request.MensajeWhatsapp,
                    AsuntoCorreo = request.AsuntoCorreo,
                    MensajeCorreo = request.MensajeCorreo
                };

                int idEvento = this.alertaDAL.InsertarEvento(evento);

                string mensajeWhatsapp = !string.IsNullOrWhiteSpace(evento.MensajeWhatsapp)
                    ? evento.MensajeWhatsapp
                    : ConstruirMensajeGenerico(tipoAlerta, evento);

                NotificarGrupo(tipoAlerta, mensajeWhatsapp);
                NotificarResponsables(tipoAlerta, mensajeWhatsapp);

                // Envío de correo a responsables por Microsoft Graph (Outlook 365) — activado por Gonzalo
                // el 30/09/2026 tras probar el App Registration AzureAdMail:*. Solo envía si el tipo de alerta
                // tiene "Email Resp." habilitado. Ver NotificarResponsablesEmail más abajo.
                string asuntoCorreo = !string.IsNullOrWhiteSpace(evento.AsuntoCorreo)
                    ? evento.AsuntoCorreo
                    : ConstruirAsuntoCorreoGenerico(tipoAlerta);
                string mensajeCorreo = !string.IsNullOrWhiteSpace(evento.MensajeCorreo)
                    ? evento.MensajeCorreo
                    : ConstruirMensajeCorreoGenerico(tipoAlerta, evento);
                NotificarResponsablesEmail(tipoAlerta, asuntoCorreo, mensajeCorreo);

                return new AlertaRegistradaBEL
                {
                    IdEvento = idEvento,
                    Area = tipoAlerta.Area,
                    CodigoTipoAlerta = tipoAlerta.Codigo,
                    Severidad = evento.Severidad,
                    DescripcionBreve = evento.DescripcionBreve
                };
            }
            catch (Exception ex)
            {
                RegistrarLogError(origenAutenticado, ex.Message, notificarEmergencia: true);
                throw;
            }
        }

        /// <summary>
        /// Obtiene los eventos registrados dentro de un rango de fechas y, opcionalmente, filtrados por estado,
        /// para consumo de dashboards externos (GET /api/alertas)
        /// </summary>
        /// <param name="fechaDesde">Límite inferior del rango; si es null, el SP acota por defecto a los últimos 7 días</param>
        /// <param name="fechaHasta">Límite superior del rango; si es null, el SP usa el día de hoy</param>
        /// <param name="estado">Filtro opcional por Estado ('No atendido', 'Atendido' o 'Cerrado')</param>
        /// <returns>Lista de eventos que cumplen los filtros, más recientes primero</returns>
        public List<EventoConsultaBEL> ObtenerEventos(DateTime? fechaDesde, DateTime? fechaHasta, string estado)
        {
            if (fechaDesde.HasValue && fechaHasta.HasValue && fechaDesde.Value > fechaHasta.Value)
                throw new Exception("FechaDesde no puede ser posterior a FechaHasta.");

            if (!string.IsNullOrWhiteSpace(estado) && estado != "No atendido" && estado != "Atendido" && estado != "Cerrado")
                throw new Exception("Estado debe ser 'No atendido', 'Atendido' o 'Cerrado'.");

            return this.alertaDAL.ObtenerEventos(fechaDesde, fechaHasta, estado);
        }

        #endregion

        #region Métodos privados

        /// <summary>
        /// Registra el error en la tabla de log compartida de Frusan y, si corresponde, avisa por WhatsApp
        /// al grupo de emergencia. Los errores de validación (ej. código de tipo de alerta inexistente) se
        /// registran sin notificar para no generar ruido por errores de uso de quien consume la API; los
        /// errores técnicos (ej. falla al insertar en TC_Evento) sí notifican.
        /// </summary>
        /// <param name="origenSistema">Sistema origen autenticado que hizo la request, para contexto en el log</param>
        /// <param name="errorDescripcion">Mensaje de error a registrar</param>
        /// <param name="notificarEmergencia">Si es true, además envía WhatsApp al grupo de emergencia</param>
        /// <param name="nombreTarea">Nombre de la tarea con que queda el registro en el log (permite filtrar por tipo de falla)</param>
        private void RegistrarLogError(string origenSistema, string errorDescripcion, bool notificarEmergencia, string nombreTarea = "IngresarAlerta")
        {
            try
            {
                var servidor = ConfigurationManager.AppSettings["executeServer"];
                var descripcionConOrigen = string.IsNullOrEmpty(origenSistema) ? errorDescripcion : $"[{origenSistema}] {errorDescripcion}";

                this.registroLogEventoErrorDAL.InsertarRegistroLogEvento(new RegistroLogEventoBEL
                {
                    FechaHora = DateTime.Now,
                    Servidor = servidor,
                    NombreTarea = nombreTarea,
                    ErrorDescripcion = descripcionConOrigen
                });

                if (notificarEmergencia)
                {
                    var grupoIdEmergencia = ConfigurationManager.AppSettings["grupoIdWhatsappGrupoEmergencia"];
                    if (!string.IsNullOrEmpty(grupoIdEmergencia))
                    {
                        var body = new StringBuilder();
                        body.AppendFormat("*Torre de Control API - Error*{0}", Environment.NewLine);
                        body.AppendFormat("Servidor: {0}{1}", servidor, Environment.NewLine);
                        body.AppendFormat("Tarea: {0}{1}", nombreTarea, Environment.NewLine);
                        body.AppendFormat("Error: {0}", descripcionConOrigen);

                        EnviarWhatsappChipTorreControl(grupoIdEmergencia, body.ToString(), false);
                    }
                }
            }
            catch
            {
                // No propagar errores de logging/notificación — la excepción original ya se relanza
            }
        }

        /// <summary>
        /// Construye el mensaje genérico de alerta (Área/Alerta/Origen/Fecha) usado cuando el sistema
        /// origen no envía un MensajeWhatsapp propio en el request
        /// </summary>
        /// <param name="tipoAlerta">Datos del tipo de alerta (área, nombre)</param>
        /// <param name="evento">Datos del evento recién insertado (origen, fecha)</param>
        /// <returns>Texto del mensaje a enviar por WhatsApp</returns>
        private string ConstruirMensajeGenerico(TipoAlertaBEL tipoAlerta, EventoBEL evento)
        {
            var body = new StringBuilder();
            body.AppendFormat("*Torre de Control*{0}", Environment.NewLine);
            body.AppendFormat("Área: {0}{1}", tipoAlerta.Area, Environment.NewLine);
            body.AppendFormat("Alerta: {0}{1}", tipoAlerta.Nombre, Environment.NewLine);
            body.AppendFormat("Origen: {0}{1}", evento.OrigenSistema, Environment.NewLine);
            body.AppendFormat("Fecha: {0}", evento.FechaOcurrencia.ToString("dd/MM/yyyy HH:mm:ss"));
            return body.ToString();
        }

        /// <summary>
        /// Punto único de envío de WhatsApp de la Torre de Control: todo mensaje (grupo, responsables y
        /// emergencia) debe salir por el chip 3 dedicado. Si existen las claves instanciaWhatsappGrupoTorreControl
        /// y tokenWhatsappGrupoTorreControl en appSettings se usa SpWtspSendMessageEx; si faltan, se mantiene el
        /// SP original SpWtspSendMessage (comportamiento anterior, chip 1-2). Los envíos individuales y de
        /// emergencia (esGrupoTorre = false) solo usan el chip 3 si además appSettings
        /// whatsappChip3Individuales = "1" (interruptor para activarlo tras probarlo; el grupo no depende de él)
        /// </summary>
        /// <param name="destino">ID de grupo (xxxx@g.us) o teléfono del responsable</param>
        /// <param name="mensaje">Texto ya armado del mensaje a enviar</param>
        /// <param name="esGrupoTorre">True si el destino es el grupo Torre de Control (comportamiento ya en producción)</param>
        private void EnviarWhatsappChipTorreControl(string destino, string mensaje, bool esGrupoTorre)
        {
            var instancia = ConfigurationManager.AppSettings["instanciaWhatsappGrupoTorreControl"];
            var token = ConfigurationManager.AppSettings["tokenWhatsappGrupoTorreControl"];
            bool chip3Habilitado = esGrupoTorre || ConfigurationManager.AppSettings["whatsappChip3Individuales"] == "1";

            if (chip3Habilitado && !string.IsNullOrEmpty(instancia) && !string.IsNullOrEmpty(token))
            {
                // Validación previa de la sesión del chip 3 (appSettings whatsappValidarInstancia: 0/ausente = apagado)
                if (!InstanciaChip3Permitida(instancia, token, destino, mensaje))
                    return;

                var respuesta = this.spWtspSendMessageDAL.EnviarMensajeWhatsappEx(instancia, token, destino, mensaje);
                RegistrarRespuestaEnvioWhatsapp(destino, respuesta);
            }
            else
            {
                var respuesta = this.spWtspSendMessageDAL.EnviarMensajeWhatsapp(destino, mensaje);
                RegistrarRespuestaEnvioWhatsapp(destino, respuesta);
            }
        }

        /// <summary>
        /// Deja en el log la respuesta que devuelve el SP de envío (columna RESPUESTA), solo si appSettings
        /// whatsappLogRespuesta = "1". No altera el flujo: nunca lanza excepción ni bloquea. Para no llenar el log en una
        /// ráfaga, cada texto distinto de respuesta se registra como máximo una vez cada 10 minutos ("ok" una vez por hora).
        /// Sirve para conocer qué responde el proveedor, p.ej. con la sesión del chip cerrada.
        /// </summary>
        /// <param name="destino">ID de grupo o teléfono al que se envió</param>
        /// <param name="respuesta">Texto devuelto por el SP; null si no devolvió filas</param>
        private void RegistrarRespuestaEnvioWhatsapp(string destino, string respuesta)
        {
            try
            {
                if (ConfigurationManager.AppSettings["whatsappLogRespuesta"] != "1")
                    return;

                var texto = string.IsNullOrWhiteSpace(respuesta) ? "(sin respuesta)" : respuesta.Replace("\r", " ").Replace("\n", " ").Trim();
                if (texto.Length > 300)
                    texto = texto.Substring(0, 300);

                var esOk = string.Equals(texto, "ok", StringComparison.OrdinalIgnoreCase);
                var minutos = esOk ? 60 : 10;
                var clave = texto.Length > 100 ? texto.Substring(0, 100) : texto;

                lock (candadoLogRespuestaWzap)
                {
                    DateTime ultimo;
                    if (ultimoLogRespuestaWzap.TryGetValue(clave, out ultimo) && (DateTime.Now - ultimo).TotalMinutes < minutos)
                        return;

                    if (ultimoLogRespuestaWzap.Count > 50)
                        ultimoLogRespuestaWzap.Clear();

                    ultimoLogRespuestaWzap[clave] = DateTime.Now;
                }

                RegistrarLogError("RespuestaWzap", string.Format("[RespuestaWzap v1] Destino {0}: respuesta del envío = {1}", destino, texto), false, "RespuestaEnvioWhatsapp");
            }
            catch
            {
                // El registro de la respuesta nunca debe afectar el envío
            }
        }

        /// <summary>
        /// Avisa por correo que la sesión de WhatsApp del chip 3 no está autenticada, a las direcciones de appSettings
        /// correosAlertaWhatsapp (separadas por coma o punto y coma). Máximo un correo cada 30 minutos para no inundar
        /// cuando llegan muchas alertas con la sesión caída. Si la clave no existe no envía nada. Nunca lanza excepción.
        /// </summary>
        /// <param name="instancia">Instancia de UltraMsg del chip 3</param>
        /// <param name="detalle">Estado informado por UltraMsg (sin token)</param>
        /// <param name="modo">Valor de whatsappValidarInstancia ("1" observar, "2" bloquear)</param>
        private void AvisarInstanciaChip3Caida(string instancia, string detalle, string modo)
        {
            try
            {
                var lista = ConfigurationManager.AppSettings["correosAlertaWhatsapp"];
                if (string.IsNullOrWhiteSpace(lista))
                    return;

                lock (candadoCorreoInstanciaChip3)
                {
                    if ((DateTime.Now - ultimoCorreoInstanciaChip3).TotalMinutes < 30)
                        return;

                    ultimoCorreoInstanciaChip3 = DateTime.Now;
                }

                var destinatarios = new List<string>();
                var vistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var correo in lista.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var limpio = correo.Trim();
                    if (limpio.Length > 0 && vistos.Add(limpio))
                        destinatarios.Add(limpio);
                }

                if (destinatarios.Count == 0)
                    return;

                var cuerpo = new StringBuilder();
                cuerpo.Append("<div style='font-family:Arial,Helvetica,sans-serif;color:#333333'>");
                cuerpo.Append("<h3 style='margin:0 0 8px'>Torre de Control: WhatsApp sin sesión</h3>");
                cuerpo.AppendFormat("<p>La sesión de WhatsApp de la instancia <strong>{0}</strong> (chip 3 Torre de Control) no está autenticada. Estado informado: <strong>{1}</strong>.</p>", instancia, detalle);
                cuerpo.Append(modo == "2"
                    ? "<p>Mientras siga así, las alertas no se envían por WhatsApp (quedan registradas en el log para reenviarlas).</p>"
                    : "<p>Es probable que las alertas no estén llegando por WhatsApp hasta que se reinicie la sesión con el chip 3.</p>");
                cuerpo.Append("<p>Hay que volver a iniciar sesión en la instancia. Este aviso se envía como máximo cada 30 minutos.</p>");
                cuerpo.Append("</div>");

                this.emailSenderDAL.EnviarCorreo(destinatarios, "Torre de Control: WhatsApp chip 3 sin sesión", cuerpo.ToString());
            }
            catch (Exception ex)
            {
                RegistrarLogError("ValidaInstancia", "[ValidaInstancia v1] Falla al enviar el correo de aviso de sesión caída: " + ex.Message, false, "ValidaInstanciaCorreo");
            }
        }

        /// <summary>
        /// Valida, antes de enviar por el chip 3, que la sesión de WhatsApp de la instancia esté abierta (UltraMsg).
        /// Controlado por appSettings whatsappValidarInstancia: ausente o "0" = apagado (comportamiento anterior);
        /// "1" = observar (consulta y deja el estado en el log, pero envía siempre); "2" = bloquear (no envía si UltraMsg
        /// informa que la sesión no está autenticada). Si no se puede consultar el estado, siempre se envía. Nunca lanza excepción.
        /// </summary>
        /// <param name="instancia">Instancia de UltraMsg del chip 3</param>
        /// <param name="token">Token de la instancia (nunca se escribe en el log)</param>
        /// <param name="destino">ID de grupo o teléfono destino (para el log cuando se bloquea)</param>
        /// <param name="mensaje">Texto del mensaje (solo el inicio se deja en el log cuando se bloquea)</param>
        /// <returns>True si corresponde enviar; false solo en modo "2" con la sesión no autenticada</returns>
        private bool InstanciaChip3Permitida(string instancia, string token, string destino, string mensaje)
        {
            try
            {
                var modo = ConfigurationManager.AppSettings["whatsappValidarInstancia"];
                if (modo != "1" && modo != "2")
                    return true;

                string detalle;
                var estado = UltraMsgChip.ObtenerEstado(instancia, token, out detalle);

                RegistrarEstadoInstanciaChip3(instancia, estado, detalle, modo);

                if (estado == EstadoInstanciaWhatsapp.NoDisponible)
                    AvisarInstanciaChip3Caida(instancia, detalle, modo);

                if (estado != EstadoInstanciaWhatsapp.NoDisponible || modo == "1")
                    return true;

                // Modo bloquear con la sesión caída: no se envía y queda registro para reenviar después
                var inicio = string.IsNullOrEmpty(mensaje) ? string.Empty : mensaje.Replace("\r", " ").Replace("\n", " ");
                if (inicio.Length > 80)
                    inicio = inicio.Substring(0, 80);

                RegistrarLogError("ValidaInstancia", string.Format("[ValidaInstancia v1] WhatsApp NO enviado a {0} (sesión {1}: {2}). Mensaje: {3}", destino, instancia, detalle, inicio), false, "NotificarWhatsappBloqueado");
                return false;
            }
            catch
            {
                // Una falla de la validación nunca debe impedir el envío
                return true;
            }
        }

        /// <summary>
        /// Deja en el log el estado de la instancia del chip 3 sin llenarlo: un registro cuando cambia el estado,
        /// o cada 10 minutos si no está disponible, o cada 60 minutos si está disponible (marca de que el chequeo corre)
        /// </summary>
        /// <param name="instancia">Instancia de UltraMsg del chip 3</param>
        /// <param name="estado">Estado clasificado de la instancia</param>
        /// <param name="detalle">Estado leído de UltraMsg o motivo de falla (sin token)</param>
        /// <param name="modo">Valor de whatsappValidarInstancia ("1" observar, "2" bloquear)</param>
        private void RegistrarEstadoInstanciaChip3(string instancia, EstadoInstanciaWhatsapp estado, string detalle, string modo)
        {
            var clave = estado + "|" + detalle;
            var minutos = estado == EstadoInstanciaWhatsapp.Disponible ? 60 : 10;

            lock (candadoLogInstanciaChip3)
            {
                if (clave == ultimoEstadoLogueadoChip3 && (DateTime.Now - ultimoLogEstadoChip3).TotalMinutes < minutos)
                    return;

                ultimoEstadoLogueadoChip3 = clave;
                ultimoLogEstadoChip3 = DateTime.Now;
            }

            RegistrarLogError("ValidaInstancia", string.Format("[ValidaInstancia v1] Instancia {0}: {1} ({2}); modo {3}", instancia, detalle, estado, modo == "2" ? "bloquear" : "observar"), false, "ValidaInstanciaChip3");
        }

        /// <summary>
        /// Envía el mensaje al grupo único WhatsApp Torre de Control (por el chip 3 vía EnviarWhatsappChipTorreControl),
        /// solo si el tipo de alerta tiene habilitada la publicación al grupo (PublicaGrupoWzap)
        /// </summary>
        /// <param name="tipoAlerta">Datos del tipo de alerta (define si corresponde publicar al grupo)</param>
        /// <param name="mensaje">Texto ya armado del mensaje a enviar</param>
        private void NotificarGrupo(TipoAlertaBEL tipoAlerta, string mensaje)
        {
            try
            {
                if (!tipoAlerta.PublicaGrupoWzap)
                    return;

                var grupoId = ConfigurationManager.AppSettings["grupoIdWhatsappGrupoTorreControl"];

                if (string.IsNullOrEmpty(grupoId))
                    return;

                EnviarWhatsappChipTorreControl(grupoId, mensaje, true);
            }
            catch (Exception ex)
            {
                // No propagar excepciones de notificación — el insert ya se realizó; solo se deja registro en el log
                RegistrarLogError(tipoAlerta.Codigo, "Falla al publicar en el grupo WhatsApp: " + ex.Message, false, "NotificarWhatsappGrupo");
            }
        }

        /// <summary>
        /// Envía el mensaje individualmente a cada responsable activo del tipo de alerta, solo si el tipo
        /// tiene habilitado el envío a responsables (AlertaResponsableWzap) y tiene responsables asociados
        /// </summary>
        /// <param name="tipoAlerta">Datos del tipo de alerta (define si corresponde notificar a responsables)</param>
        /// <param name="mensaje">Texto ya armado del mensaje a enviar</param>
        private void NotificarResponsables(TipoAlertaBEL tipoAlerta, string mensaje)
        {
            try
            {
                if (!tipoAlerta.AlertaResponsableWzap)
                    return;

                var responsables = this.alertaDAL.ObtenerResponsables(tipoAlerta.IdTipoAlerta);

                if (responsables == null || responsables.Count == 0)
                    return;

                foreach (var responsable in responsables)
                {
                    var telefono = NormalizarTelefono(responsable.Telefono);

                    if (string.IsNullOrEmpty(telefono))
                        continue;

                    try
                    {
                        EnviarWhatsappChipTorreControl(telefono, mensaje, false);
                    }
                    catch (Exception ex)
                    {
                        // No interrumpir el envío al resto de responsables por la falla de uno; se deja registro en el log
                        RegistrarLogError(tipoAlerta.Codigo, string.Format("Falla al enviar WhatsApp a {0} ({1}): {2}", responsable.Nombre, telefono, ex.Message), false, "NotificarWhatsappResponsable");
                    }
                }
            }
            catch (Exception ex)
            {
                // No propagar excepciones de notificación — el insert ya se realizó; solo se deja registro en el log
                RegistrarLogError(tipoAlerta.Codigo, "Falla al notificar por WhatsApp a responsables: " + ex.Message, false, "NotificarWhatsappResponsable");
            }
        }

        /// <summary>
        /// Normaliza un teléfono para WhatsApp dejando solo los dígitos y el "+" inicial (si lo tenía),
        /// eliminando espacios, guiones, paréntesis y cualquier otro carácter. Ej.: "+569 6140 9135" → "+56961409135"
        /// </summary>
        /// <param name="telefono">Teléfono tal como está registrado en el mantenedor de responsables</param>
        /// <returns>Teléfono normalizado, o null si viene vacío o no contiene dígitos</returns>
        private static string NormalizarTelefono(string telefono)
        {
            if (string.IsNullOrWhiteSpace(telefono))
                return null;

            var normalizado = new StringBuilder();
            var textoLimpio = telefono.Trim();

            if (textoLimpio.StartsWith("+"))
                normalizado.Append('+');

            foreach (var caracter in textoLimpio)
            {
                if (char.IsDigit(caracter))
                    normalizado.Append(caracter);
            }

            return normalizado.ToString().Trim('+').Length == 0 ? null : normalizado.ToString();
        }

        /// <summary>
        /// Construye el asunto genérico de correo usado cuando el sistema origen no envía un AsuntoCorreo
        /// propio en el request. Desde el 03/11/2026 es solo el nombre de la alerta, sin el prefijo
        /// "Torre de Control" (el remitente ya lo indica; pedido de Max)
        /// </summary>
        /// <param name="tipoAlerta">Datos del tipo de alerta (nombre)</param>
        /// <returns>Texto del asunto del correo</returns>
        private string ConstruirAsuntoCorreoGenerico(TipoAlertaBEL tipoAlerta)
        {
            return tipoAlerta.Nombre;
        }

        /// <summary>
        /// Construye el cuerpo HTML genérico de correo (Área/Alerta/Origen/Fecha) usado cuando el sistema
        /// origen no envía un MensajeCorreo propio en el request
        /// </summary>
        /// <param name="tipoAlerta">Datos del tipo de alerta (área, nombre)</param>
        /// <param name="evento">Datos del evento recién insertado (origen, fecha)</param>
        /// <returns>Cuerpo HTML del correo a enviar</returns>
        private string ConstruirMensajeCorreoGenerico(TipoAlertaBEL tipoAlerta, EventoBEL evento)
        {
            var body = new StringBuilder();
            body.Append("<div style='font-family:Arial,Helvetica,sans-serif;color:#333333'>");
            body.Append("<h3 style='margin:0 0 8px'>Torre de Control</h3>");
            body.AppendFormat("<p><strong>Área:</strong> {0}</p>", tipoAlerta.Area);
            body.AppendFormat("<p><strong>Alerta:</strong> {0}</p>", tipoAlerta.Nombre);
            body.AppendFormat("<p><strong>Origen:</strong> {0}</p>", evento.OrigenSistema);
            body.AppendFormat("<p><strong>Fecha:</strong> {0}</p>", evento.FechaOcurrencia.ToString("dd/MM/yyyy HH:mm:ss"));
            body.Append("</div>");
            return body.ToString();
        }

        /// <summary>
        /// Envía un único correo con todos los responsables activos del tipo de alerta en "Para", solo si el tipo
        /// tiene habilitado el envío de correo a responsables (AlertaResponsableEmail) y tiene responsables
        /// con email asociado. Se invoca desde IngresarAlerta y envía por Microsoft Graph (EmailSenderDAL).
        /// </summary>
        /// <param name="tipoAlerta">Datos del tipo de alerta (define si corresponde notificar a responsables)</param>
        /// <param name="asunto">Asunto ya armado del correo a enviar</param>
        /// <param name="cuerpoHtml">Cuerpo HTML ya armado del correo a enviar</param>
        private void NotificarResponsablesEmail(TipoAlertaBEL tipoAlerta, string asunto, string cuerpoHtml)
        {
            try
            {
                if (!tipoAlerta.AlertaResponsableEmail)
                    return;

                var responsables = this.alertaDAL.ObtenerResponsables(tipoAlerta.IdTipoAlerta);

                if (responsables == null || responsables.Count == 0)
                    return;

                // Un solo correo por alerta con todos los responsables en "Para" (pedido de gerencia, 11/12/2026)
                var destinatarios = new List<string>();
                var vistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var responsable in responsables)
                {
                    if (string.IsNullOrWhiteSpace(responsable.Email))
                        continue;

                    var email = responsable.Email.Trim();
                    if (vistos.Add(email))
                        destinatarios.Add(email);
                }

                if (destinatarios.Count == 0)
                    return;

                try
                {
                    this.emailSenderDAL.EnviarCorreo(destinatarios, asunto, cuerpoHtml);
                    System.Diagnostics.Trace.WriteLine(string.Format("[CorreoUnico v1] {0}: 1 correo a {1} destinatarios", tipoAlerta.Codigo, destinatarios.Count));
                }
                catch (Exception ex)
                {
                    RegistrarLogError(tipoAlerta.Codigo, string.Format("[CorreoUnico v1] Falla al enviar correo único a {0}: {1}", string.Join(", ", destinatarios), ex.Message), false, "NotificarEmailResponsable");
                }
            }
            catch (Exception ex)
            {
                // No propagar excepciones de notificación — el insert ya se realizó; solo se deja registro en el log
                RegistrarLogError(tipoAlerta.Codigo, "Falla al notificar por correo a responsables: " + ex.Message, false, "NotificarEmailResponsable");
            }
        }

        #endregion

        #region IDisposable Implementation

        ~AlertaBLL()
        {
            this.Dispose(false);
        }

        /// <summary>
        /// Libera los recursos administrados utilizados por la instancia
        /// </summary>
        public void Dispose()
        {
            this.Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Libera los recursos administrados y no administrados según el parámetro disposing
        /// </summary>
        /// <param name="disposing"></param>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposing) return;
            this.alertaDAL?.Dispose();
            this.spWtspSendMessageDAL?.Dispose();
            this.registroLogEventoErrorDAL?.Dispose();
            this.emailSenderDAL?.Dispose();
        }

        #endregion
    }
}
